using System.Collections.Concurrent;
using System.Numerics;
using SmartX.Api.Data;
using SmartX.Core.Collections;
using SmartX.Core.Contracts;
using SmartX.Core.Engagement;
using SmartX.Core.Models;
using SmartX.Core.Telemetry;
using SmartX.Core.Topology;

namespace SmartX.Api.Services;

/// <summary>
/// The live system of record: registered nodes and their recent telemetry, held in memory.
/// </summary>
/// <remarks>
/// Every read and every lookup on the hot path is served from these structures, not from
/// SQLite. The database behind <see cref="GatewayStore"/> is a durability layer either side
/// of that — registrations are replayed into this dictionary at startup, and readings are
/// copied out to the archive by a background writer. Part 2 is where the volatile paths pick
/// up queues, priority queues and stacks.
/// </remarks>
public sealed class SensorRegistry(GatewayStore store, ILogger<SensorRegistry> logger)
{
    private readonly ConcurrentDictionary<string, SensorProfile> _profiles = new(StringComparer.OrdinalIgnoreCase);

    // Raw bursts per device (jagged arrays), then the readings promoted out of them (List<T>).
    // The rolling window lives in the scoring engine; this class keeps no second copy of it.
    private readonly ConcurrentDictionary<string, TelemetryBatchBuffer> _batches = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, List<SensorReading>> _promoted = new(StringComparer.OrdinalIgnoreCase);

    // The previous typed packet per device, so a new one can be differenced through generic math.
    private readonly ConcurrentDictionary<string, ITelemetryPacket> _lastPackets = new(StringComparer.OrdinalIgnoreCase);

    private const int PromotedHistoryLimit = 5000;

    private readonly SignalIntegrityEngine _integrity = new();
    private long _totalPackets;

    /// <summary>
    /// Raised after every reading is scored, from whichever path it came in on. Part 2's
    /// timelines and alert tracking listen here rather than being wired into each path.
    /// </summary>
    public event Action<IngestedReading>? Ingested;

    public IReadOnlyCollection<SensorProfile> Profiles => _profiles.Values.ToList();

    public long TotalPackets => Interlocked.Read(ref _totalPackets);

    public bool TryGet(string macAddress, out SensorProfile profile) =>
        _profiles.TryGetValue(Normalise(macAddress), out profile!);

    /// <summary>
    /// Registers a node and waits for the row to be written, so a caller that gets a 201 knows
    /// the registration survives a restart, and telemetry for it never races its own key.
    /// </summary>
    public async Task<SensorProfile> RegisterAsync(
        SensorRegistrationRequest request, CancellationToken cancellationToken = default)
    {
        var mac = Normalise(request.MacAddress);

        var profile = new SensorProfile
        {
            MacAddress = mac,
            DisplayName = request.DisplayName.Trim(),
            Location = request.Location.Trim(),
            Category = request.Category,
            Metric = request.Metric.Trim(),
            Unit = request.Unit.Trim(),
            ExpectedMin = Math.Min(request.ExpectedMin, request.ExpectedMax),
            ExpectedMax = Math.Max(request.ExpectedMin, request.ExpectedMax),
            Notes = request.Notes?.Trim()
        };

        Track(profile);

        try
        {
            await store.SaveProfileAsync(profile, cancellationToken);
        }
        catch
        {
            // Not saved means not registered: take it back out so memory and disk agree.
            Untrack(mac);
            throw;
        }

        return profile;
    }

    /// <summary>
    /// Replays a profile read back from SQLite into the live structures without writing it
    /// out again.
    /// </summary>
    public void Restore(SensorProfile profile) => Track(profile);

    /// <summary>
    /// Edits a registration in place. The profile object in the dictionary is mutated rather
    /// than replaced, so its rolling window, integrity score and attachments carry straight
    /// through — an operator recalibrating a threshold must not reset the node's history.
    /// </summary>
    /// <remarks>
    /// The scoring engine reads the envelope off the profile on every observation and never
    /// caches it, so a new threshold applies to the very next reading.
    /// </remarks>
    public async Task<SensorProfile?> UpdateAsync(
        string macAddress, SensorUpdateRequest request, CancellationToken cancellationToken = default)
    {
        if (!_profiles.TryGetValue(Normalise(macAddress), out var profile)) return null;

        profile.DisplayName = request.DisplayName.Trim();
        profile.Location = request.Location.Trim();
        profile.Category = request.Category;
        profile.ExpectedMin = Math.Min(request.ExpectedMin, request.ExpectedMax);
        profile.ExpectedMax = Math.Max(request.ExpectedMin, request.ExpectedMax);
        profile.Notes = request.Notes?.Trim();

        await store.SaveProfileAsync(profile, cancellationToken);

        logger.LogInformation("Updated registration for {Mac} ({Name}).", profile.MacAddress, profile.DisplayName);
        return profile;
    }

    private void Track(SensorProfile profile)
    {
        var mac = profile.MacAddress;
        _profiles[mac] = profile;
        _batches[mac] = new TelemetryBatchBuffer(mac, profile.Unit);
        _promoted[mac] = [];
    }

    private void Untrack(string mac)
    {
        _profiles.TryRemove(mac, out _);
        _batches.TryRemove(mac, out _);
        _promoted.TryRemove(mac, out _);
        _lastPackets.TryRemove(mac, out _);
        _integrity.Forget(mac);
    }

    /// <summary>
    /// Puts every node's saved score, streaks and last readings back after a restart, so the
    /// record an operator has been watching build up is still there when they come back.
    /// </summary>
    public async Task<int> RestoreScoresAsync(CancellationToken cancellationToken = default)
    {
        var saved = await store.LoadIntegrityStatesAsync(cancellationToken);
        var restored = 0;

        foreach (var record in saved)
        {
            if (!_profiles.TryGetValue(record.MacAddress, out var profile)) continue;

            var recent = await store.LoadRecentAsync(profile.MacAddress, SignalIntegrityEngine.WindowSize, cancellationToken);
            var readings = recent
                .AsEnumerable()
                .Reverse()
                .Where(r => double.IsFinite(r.Value))
                .Select(r => new SensorReading(r.Value, profile.Unit, r.CapturedAt))
                .ToList();

            _integrity.Restore(new IntegrityStateSnapshot(
                record.MacAddress, record.Score, record.CleanStreak, record.BestStreak,
                record.AnomalyCount, record.TotalPackets, record.LastSeen), readings);

            restored++;
        }

        return restored;
    }

    /// <summary>Writes every node's scoring state out. Called on a timer and at shutdown.</summary>
    public Task<int> SaveScoresAsync(CancellationToken cancellationToken = default) =>
        store.SaveIntegrityStatesAsync(_integrity.ExportStates(), cancellationToken);

    /// <summary>Mean integrity score across the fleet, without building the whole grid.</summary>
    public double FleetScore()
    {
        var now = DateTimeOffset.UtcNow;
        var scores = _profiles.Values.Select(p => _integrity.Snapshot(p, now).SignalIntegrityScore).ToList();
        return scores.Count == 0 ? 100d : Math.Round(scores.Average(), 1);
    }

    /// <summary>Current score for one node, or null if it is not registered.</summary>
    public double? ScoreFor(string macAddress) =>
        _profiles.TryGetValue(Normalise(macAddress), out var profile)
            ? _integrity.Snapshot(profile, DateTimeOffset.UtcNow).SignalIntegrityScore
            : null;

    /// <summary>
    /// Deregisters a device and removes everything it owns: the in-memory structures, the
    /// database rows via the cascade, and the encrypted attachment files on disk.
    /// </summary>
    /// <remarks>
    /// The database delete is awaited rather than fired and forgotten, so a caller that gets
    /// a success response knows the rows are actually gone. The order matters: the database
    /// is the authority, so it goes first. If the file cleanup then fails, the result is a
    /// few orphaned files rather than rows pointing at nothing.
    /// </remarks>
    public async Task<DeviceDeletion?> RemoveAsync(
        string macAddress, AttachmentStore attachments, CancellationToken cancellationToken = default)
    {
        var mac = Normalise(macAddress);

        // The profile comes out first and atomically, so two concurrent deletes cannot both proceed.
        if (!_profiles.TryRemove(mac, out _)) return null;
        Untrack(mac);

        var deletion = await store.DeleteProfileAsync(mac, cancellationToken);
        var files = attachments.PurgeDevice(mac);

        logger.LogInformation(
            "Deregistered {Mac}: {Attachments} attachment rows, {Telemetry} telemetry rows, " +
            "{Files} files on disk, {Buffered} buffered readings discarded.",
            mac, deletion.AttachmentRows, deletion.TelemetryRows, files,
            deletion.DiscardedBufferedReadings);

        return deletion;
    }

    /// <summary>
    /// The one place the gateway picks a concrete payload type. Everything downstream of here
    /// stays generic.
    /// </summary>
    public IngestResultDto Ingest(SensorProfile profile, TelemetryIngestRequest request)
    {
        var capturedAt = request.CapturedAt ?? DateTimeOffset.UtcNow;
        ITelemetryPacket packet;
        IntegrityEvent? scored;
        string? change = null;
        double numeric;

        switch (request.Kind)
        {
            case PayloadKind.Integer:
            {
                var typed = TelemetryPacket.Create(profile.MacAddress, profile.Metric,
                    (int)Math.Round(request.NumericValue), profile.Unit, capturedAt);
                scored = _integrity.Observe(profile, typed);
                change = ChangeSincePrevious(typed);
                packet = typed;
                numeric = typed.Payload;
                break;
            }
            case PayloadKind.Boolean:
            {
                var typed = TelemetryPacket.Create(profile.MacAddress, profile.Metric,
                    request.BooleanValue, profile.Unit, capturedAt);
                scored = _integrity.ObserveState(profile, typed);
                _lastPackets[profile.MacAddress] = typed;
                packet = typed;
                numeric = typed.Payload ? 1d : 0d;
                break;
            }
            default:
            {
                var typed = TelemetryPacket.Create(profile.MacAddress, profile.Metric,
                    (float)request.NumericValue, profile.Unit, capturedAt);
                scored = _integrity.Observe(profile, typed);
                change = ChangeSincePrevious(typed);
                packet = typed;
                numeric = typed.Payload;
                break;
            }
        }

        var snapshot = Complete(profile, numeric, capturedAt, scored);

        return new IngestResultDto(
            profile.MacAddress,
            profile.Metric,
            packet.FormatPayload(),
            packet.PayloadTypeName,
            (TelemetryQualityDto)(int)packet.Quality,
            snapshot.State,
            snapshot.SignalIntegrityScore,
            snapshot.CleanStreak,
            change);
    }

    /// <summary>
    /// Differences a packet against the device's previous one through generic math. Both are
    /// <see cref="TelemetryPacket{T}"/> of the same T, so the subtraction runs on the real
    /// float or int with no boxing; a device whose payload type changed has no delta.
    /// </summary>
    private string? ChangeSincePrevious<T>(TelemetryPacket<T> packet) where T : struct, INumber<T>
    {
        var previous = _lastPackets.TryGetValue(packet.DeviceId, out var last) ? last as TelemetryPacket<T> : null;
        _lastPackets[packet.DeviceId] = packet;

        if (previous is null) return null;

        var delta = TelemetryPacket.Delta(packet, previous);
        return T.IsNegative(delta.Payload) ? delta.FormatPayload() : "+" + delta.FormatPayload();
    }

    /// <summary>The steps every reading shares once it has been scored, whichever path it took.</summary>
    private DeviceHealthSnapshot Complete(SensorProfile profile, double value, DateTimeOffset capturedAt, IntegrityEvent? scored)
    {
        if (scored is not null) store.RecordEvent(scored);

        // Buffered, not written here. The archive must never sit in the ingest path.
        store.Record(profile.MacAddress, value, profile.Unit, capturedAt);
        Interlocked.Increment(ref _totalPackets);

        var snapshot = _integrity.Snapshot(profile, DateTimeOffset.UtcNow);
        Ingested?.Invoke(new IngestedReading(profile, value, capturedAt, snapshot, scored));
        return snapshot;
    }

    /// <summary>
    /// Stages a burst into the device's jagged history, aligns the recent bursts into a
    /// rectangular window, and promotes the new burst into <c>List&lt;SensorReading&gt;</c>.
    /// </summary>
    public BatchIngestResultDto IngestBatch(SensorProfile profile, double[] samples, DateTimeOffset capturedAt)
    {
        const int windowRows = 8;

        var buffer = _batches.GetOrAdd(profile.MacAddress,
            _ => new TelemetryBatchBuffer(profile.MacAddress, profile.Unit));

        int stagedBatches, stagedSamples;
        int[] rowLengths;
        double[,] aligned;
        List<SensorReading> promoted;

        // One device's buffer is used by one burst at a time; different devices never contend.
        lock (buffer)
        {
            buffer.StageBatch(samples, capturedAt);

            stagedBatches = buffer.BatchCount;
            stagedSamples = buffer.TotalSamples;
            rowLengths = buffer.Batches.ToArray().TakeLast(windowRows).Select(r => r.Length).ToArray();

            // As wide as the longest recent burst, so shorter rows are visibly padded.
            aligned = buffer.BuildAlignedWindow(windowRows, Math.Max(1, buffer.LongestRow(windowRows)));
            promoted = buffer.PromoteLatest();
        }

        var means = TelemetryBatchBuffer.ColumnMeans(aligned);
        var history = _promoted.GetOrAdd(profile.MacAddress, _ => []);
        int totalPromoted;

        lock (history)
        {
            history.AddRange(promoted);
            // Bounded, or a long demo run eats memory. The archive keeps the full record.
            if (history.Count > PromotedHistoryLimit) history.RemoveRange(0, history.Count - PromotedHistoryLimit);
            totalPromoted = history.Count;
        }

        foreach (var reading in promoted)
        {
            Complete(profile, reading.Value, reading.CapturedAt, _integrity.Observe(profile, reading));
        }

        var rows = aligned.GetLength(0);
        var columns = aligned.GetLength(1);

        return new BatchIngestResultDto(
            profile.MacAddress,
            stagedBatches,
            stagedSamples,
            promoted.Count,
            rows,
            columns,
            means,
            $"Staged burst {stagedBatches} of up to {buffer.Capacity} in the jagged history " +
            $"(row lengths {string.Join(", ", rowLengths)}), aligned the last {rows} " +
            $"{(rows == 1 ? "burst" : "bursts")} into a {rows}x{columns} matrix padding short rows " +
            $"with their own mean, then promoted {promoted.Count} readings into List<SensorReading> " +
            $"({totalPromoted} held for this node).",
            rowLengths,
            totalPromoted);
    }

    public PulseGridDto BuildPulseGrid()
    {
        var now = DateTimeOffset.UtcNow;
        var snapshots = _profiles.Values
            .Select(p => _integrity.Snapshot(p, now))
            .OrderBy(s => s.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        // One tree build and one recursive search per device, rather than a round trip per
        // tile. The path is what the walk actually resolved, not the string the operator typed.
        var root = DeploymentProfileBuilder.Build(_profiles.Values);
        foreach (var snapshot in snapshots)
        {
            var path = DeploymentValidator.FindPathToDevice(root, snapshot.MacAddress);
            snapshot.DeploymentPath = path;
            snapshot.DeploymentDepth = path is null ? 0 : path.Split(" -> ").Length;
        }

        var triage = snapshots
            .Where(s => s.State != HealthState.Nominal)
            .OrderByDescending(s => s.Severity)
            .ThenByDescending(s => s.ZScore)
            .Take(4)
            .ToList();

        var fleetScore = snapshots.Count == 0 ? 100d : Math.Round(snapshots.Average(s => s.SignalIntegrityScore), 1);

        return new PulseGridDto(
            now,
            snapshots.Count,
            TotalPackets,
            fleetScore,
            snapshots.Count(s => s.State == HealthState.Nominal),
            snapshots.Count(s => s.State is HealthState.Drifting or HealthState.Anomalous or HealthState.Critical),
            snapshots.Count(s => s.State == HealthState.Offline),
            snapshots,
            triage);
    }

    /// <summary>Starts a node's scoring baseline again after a deliberate change to what it does.</summary>
    public void Rebaseline(string macAddress) => _integrity.Rebaseline(Normalise(macAddress));

    public IReadOnlyList<SensorReading> RecentReadings(string macAddress, int max) =>
        _integrity.RecentReadings(Normalise(macAddress), max);

    /// <summary>Latest reading for a node, or null if it has never reported.</summary>
    public SensorReading? LatestReading(string macAddress) =>
        _integrity.TryGetLatest(Normalise(macAddress), out var reading) ? reading : null;

    /// <summary>
    /// Combines the latest reading from two meters through the overloaded operators, and the
    /// same pair as typed packets through generic math.
    /// </summary>
    /// <remarks>
    /// The unit check is the operator's own: <c>+</c> throws on a mismatch, and that refusal is
    /// what the caller sees. Nothing here checks units first and steps around it.
    /// </remarks>
    public AggregationResultDto? Aggregate(string leftMac, string rightMac)
    {
        if (!TryGet(leftMac, out var left) || !TryGet(rightMac, out var right)) return null;

        var leftReading = LatestReading(left.MacAddress) ?? SensorReading.Empty(left.Unit);
        var rightReading = LatestReading(right.MacAddress) ?? SensorReading.Empty(right.Unit);

        SensorReading sum, delta;
        bool exceeds;

        try
        {
            sum = leftReading + rightReading;
            delta = leftReading - rightReading;
            exceeds = leftReading > rightReading;
        }
        catch (InvalidOperationException ex)
        {
            return new AggregationResultDto(
                left.MacAddress, right.MacAddress,
                leftReading.ToString(), rightReading.ToString(),
                "—", "—", false, left.Unit,
                $"Refused by the '+' overload: {ex.Message}",
                null);
        }

        // The same pair through TelemetryPacket<T>'s INumber<T> aggregate. It refuses unrelated
        // metrics as the operator refuses unrelated units.
        string? packetSum;
        try
        {
            var packets = TelemetryPacket.Aggregate(
                TelemetryPacket.Create(left.MacAddress, left.Metric, leftReading.Value, left.Unit, leftReading.CapturedAt),
                TelemetryPacket.Create(right.MacAddress, right.Metric, rightReading.Value, right.Unit, rightReading.CapturedAt));
            packetSum = packets.ToString();
        }
        catch (InvalidOperationException ex)
        {
            packetSum = ex.Message;
        }

        return new AggregationResultDto(
            left.MacAddress, right.MacAddress,
            leftReading.ToString(), rightReading.ToString(),
            sum.ToString(), delta.ToString(), exceeds, left.Unit,
            $"aggregate = {left.DisplayName} + {right.DisplayName}, folding " +
            $"{sum.SampleCount} samples into one unit-checked reading.",
            packetSum);
    }

    public static string Normalise(string macAddress) =>
        (macAddress ?? "").Trim().Replace('-', ':').ToUpperInvariant();
}

/// <summary>One reading after scoring, as published by <see cref="SensorRegistry.Ingested"/>.</summary>
public sealed record IngestedReading(
    SensorProfile Profile,
    double Value,
    DateTimeOffset CapturedAt,
    DeviceHealthSnapshot Snapshot,
    IntegrityEvent? Anomaly);
