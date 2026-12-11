using System.Diagnostics;
using SmartX.Core.Collections;
using SmartX.Core.Contracts;
using SmartX.Core.Models;

namespace SmartX.Api.Services;

public sealed class PipelineFullException() : Exception("The ingestion queue is full. Retry shortly.");

/// <summary>
/// Every telemetry packet that hits <c>/api/telemetry/ingest</c> passes through here before it
/// is scored: a FIFO <see cref="Queue{T}"/> for ordinary packets, and a
/// <see cref="PriorityQueue{TElement,TPriority}"/> that lets critical ones jump it.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why a queue at all.</b> Requests arrive on many threads at once; scoring has to happen
/// one packet at a time per node, in arrival order, or a node's rolling window would see its
/// readings shuffled. The endpoint therefore only enqueues, and a single consumer drains the
/// queue in order. A <c>Queue&lt;T&gt;</c> gives exactly first-in-first-out with O(1) enqueue and
/// dequeue.
/// </para>
/// <para>
/// <b>Why a priority lane.</b> A severe power spike or a moisture reading far below its floor
/// must not wait behind a backlog of routine readings. Each packet is classified as it arrives:
/// anything outside its node's envelope goes into the priority queue, keyed by how far outside
/// it is, with arrival order breaking ties. The consumer always empties the priority queue
/// before taking the next ordinary packet, so the worst reading in the system is always the
/// next one processed. PriorityQueue is a four-ary min-heap, so that costs O(log n) per packet.
/// </para>
/// <para>
/// The endpoint still answers with the scored result: each packet carries a completion source
/// the consumer resolves, so callers see the same response as before, after their turn.
/// </para>
/// </remarks>
public sealed class TelemetryPipeline(SensorRegistry registry, ILogger<TelemetryPipeline> logger) : BackgroundService
{
    private const int MaxStandardDepth = 20_000;

    private sealed class Pending
    {
        public required long Sequence { get; init; }
        public required SensorProfile Profile { get; init; }
        public required TelemetryIngestRequest Request { get; init; }
        public required PipelineLane Lane { get; init; }
        public required long EnqueuedAt { get; init; }

        /// <summary>A load-test packet passes through the queue but is not scored or archived.</summary>
        public bool IsLoadTest { get; init; }

        public TaskCompletionSource<IngestResultDto> Completion { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public double WaitMs { get; set; }
        public int StandardDepthWhenProcessed { get; set; }
    }

    private readonly Queue<Pending> _standard = new();

    // Lower priority value is served first: more negative urgency means further out of range.
    private readonly PriorityQueue<Pending, (int Urgency, long Sequence)> _priority = new();

    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _available = new(0);
    private long _sequence;

    // Statistics, written only by the single consumer and read under the lock.
    private long _standardProcessed, _priorityProcessed, _rejected;
    private double _standardWaitMs, _priorityWaitMs;
    private int _peakStandardDepth;
    private readonly TelemetryRingBuffer<ProcessedPacketDto> _recent = new(40);

    /// <summary>Queues one reading and completes when it has been scored.</summary>
    public Task<IngestResultDto> SubmitAsync(
        SensorProfile profile, TelemetryIngestRequest request, CancellationToken cancellationToken = default)
    {
        var pending = Create(profile, request, isLoadTest: false);

        lock (_gate)
        {
            if (pending.Lane == PipelineLane.Standard && _standard.Count >= MaxStandardDepth)
            {
                _rejected++;
                throw new PipelineFullException();
            }

            Enqueue(pending);
        }

        _available.Release();
        return pending.Completion.Task.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// The high-priority demonstration: queue <paramref name="backgroundLoad"/> routine
    /// load-test packets, then one critical reading, in the same instant — and show that the
    /// critical reading is processed first.
    /// </summary>
    public async Task<SimulateAlertResultDto> SimulateCriticalAsync(
        SensorProfile profile, int backgroundLoad, CancellationToken cancellationToken = default)
    {
        var span = Math.Max(1d, profile.ExpectedMax - profile.ExpectedMin);
        var critical = profile.Category == SensorCategory.Actuator
            ? profile.ExpectedMax + 1d
            : profile.ExpectedMax + span * 0.6;

        var request = new TelemetryIngestRequest
        {
            MacAddress = profile.MacAddress,
            Kind = PayloadKind.Float,
            NumericValue = Math.Round(critical, 2),
            CapturedAt = DateTimeOffset.UtcNow
        };

        var routine = new TelemetryIngestRequest { MacAddress = profile.MacAddress, Kind = PayloadKind.Float, NumericValue = profile.ExpectedMin };
        var pending = Create(profile, request, isLoadTest: false);

        int queuedAhead;
        lock (_gate)
        {
            for (var i = 0; i < backgroundLoad; i++) Enqueue(Create(profile, routine, isLoadTest: true));
            queuedAhead = _standard.Count;
            Enqueue(pending);
        }

        _available.Release(backgroundLoad + 1);

        await pending.Completion.Task.WaitAsync(cancellationToken);

        return new SimulateAlertResultDto(
            profile.MacAddress,
            profile.DisplayName,
            $"{request.NumericValue:0.##} {profile.Unit}",
            Math.Round(pending.WaitMs, 3),
            queuedAhead,
            pending.StandardDepthWhenProcessed,
            $"Queued behind {queuedAhead} routine packets, processed in {pending.WaitMs:0.###} ms with " +
            $"{pending.StandardDepthWhenProcessed} of them still waiting: the priority queue let it jump the line.");
    }

    public PipelineStatsDto Stats()
    {
        lock (_gate)
        {
            return new PipelineStatsDto(
                _standard.Count,
                _priority.Count,
                _peakStandardDepth,
                _standardProcessed,
                _priorityProcessed,
                Math.Round(_standardWaitMs, 3),
                Math.Round(_priorityWaitMs, 3),
                _rejected,
                _recent.SnapshotNewestFirst(20));
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await _available.WaitAsync(stoppingToken);

                Pending? next;
                PipelineLane lane;
                int standardLeft;

                lock (_gate)
                {
                    // The whole point: anything critical goes before anything routine.
                    if (_priority.TryDequeue(out next, out _)) lane = PipelineLane.Priority;
                    else if (_standard.TryDequeue(out next)) lane = PipelineLane.Standard;
                    else continue;
                    standardLeft = _standard.Count;
                }

                Process(next, lane, standardLeft);
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }

        // Anything still queued at shutdown is failed rather than left hanging.
        lock (_gate)
        {
            while (_priority.TryDequeue(out var p, out _)) p.Completion.TrySetCanceled();
            while (_standard.TryDequeue(out var p)) p.Completion.TrySetCanceled();
        }
    }

    private void Process(Pending pending, PipelineLane lane, int standardLeft)
    {
        pending.WaitMs = Stopwatch.GetElapsedTime(pending.EnqueuedAt).TotalMilliseconds;
        pending.StandardDepthWhenProcessed = standardLeft;

        try
        {
            if (pending.IsLoadTest)
            {
                Record(lane, pending.WaitMs, null);
                pending.Completion.TrySetResult(null!);
                return;
            }

            var result = registry.Ingest(pending.Profile, pending.Request);

            // A valve's state reads as its position, not as "true state".
            var shown = pending.Request.Kind == PayloadKind.Boolean
                ? (pending.Request.BooleanValue ? "open" : "shut")
                : $"{result.FormattedValue} {pending.Profile.Unit}".Trim();

            Record(lane, pending.WaitMs, new ProcessedPacketDto(
                pending.Sequence, pending.Profile.MacAddress, pending.Profile.DisplayName, lane,
                shown, result.State, DateTimeOffset.UtcNow, Math.Round(pending.WaitMs, 3)));

            pending.Completion.TrySetResult(result);
        }
        catch (Exception ex)
        {
            // One bad packet fails its own request; the consumer carries on with the next.
            logger.LogWarning(ex, "Could not process a packet for {Mac}.", pending.Profile.MacAddress);
            pending.Completion.TrySetException(ex);
        }
    }

    private void Record(PipelineLane lane, double waitMs, ProcessedPacketDto? packet)
    {
        lock (_gate)
        {
            // Exponentially weighted, so the figure follows current load rather than all history.
            if (lane == PipelineLane.Priority)
            {
                _priorityProcessed++;
                _priorityWaitMs = _priorityProcessed == 1 ? waitMs : _priorityWaitMs * 0.8 + waitMs * 0.2;
            }
            else
            {
                _standardProcessed++;
                _standardWaitMs = _standardProcessed == 1 ? waitMs : _standardWaitMs * 0.95 + waitMs * 0.05;
            }

            if (packet is not null) _recent.Add(packet);
        }
    }

    private Pending Create(SensorProfile profile, TelemetryIngestRequest request, bool isLoadTest)
    {
        var (lane, _) = Classify(profile, request);
        return new Pending
        {
            Sequence = Interlocked.Increment(ref _sequence),
            Profile = profile,
            Request = request,
            Lane = isLoadTest ? PipelineLane.Standard : lane,
            EnqueuedAt = Stopwatch.GetTimestamp(),
            IsLoadTest = isLoadTest
        };
    }

    // Must be called under _gate.
    private void Enqueue(Pending pending)
    {
        if (pending.Lane == PipelineLane.Priority)
        {
            var (_, urgency) = Classify(pending.Profile, pending.Request);
            _priority.Enqueue(pending, (urgency, pending.Sequence));
        }
        else
        {
            _standard.Enqueue(pending);
            if (_standard.Count > _peakStandardDepth) _peakStandardDepth = _standard.Count;
        }
    }

    /// <summary>
    /// Outside the node's envelope means critical. The further outside, relative to the size of
    /// the envelope, the more urgent — so a reading 3× past its bound beats one just over it.
    /// </summary>
    private static (PipelineLane Lane, int Urgency) Classify(SensorProfile profile, TelemetryIngestRequest request)
    {
        var value = request.Kind == PayloadKind.Boolean ? (request.BooleanValue ? 1d : 0d) : request.NumericValue;
        var span = Math.Max(1e-9, profile.ExpectedMax - profile.ExpectedMin);

        var excess = value > profile.ExpectedMax ? (value - profile.ExpectedMax) / span
            : value < profile.ExpectedMin ? (profile.ExpectedMin - value) / span
            : 0d;

        return excess > 0
            ? (PipelineLane.Priority, -(int)Math.Min(1_000_000d, Math.Ceiling(excess * 1000d)))
            : (PipelineLane.Standard, 0);
    }
}
