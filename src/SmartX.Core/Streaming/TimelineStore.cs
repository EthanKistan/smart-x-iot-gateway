using System.Diagnostics;
using SmartX.Core.Trees;

namespace SmartX.Core.Streaming;

/// <summary>One point on a device's timeline.</summary>
public readonly record struct TimelinePoint(DateTimeOffset At, double Value);

/// <summary>
/// Per-device sensor history, ordered by timestamp in an <see cref="AvlTree{TKey,TValue}"/>.
/// It backs both Part 2's live timeline chart and Part 3's historical telemetry log.
/// </summary>
/// <remarks>
/// <para>
/// Readings do not always arrive in time order: a burst is stamped with the moments its
/// samples were taken, and a device that reconnects flushes older readings late. The tree keeps
/// the series in timestamp order however it arrives, each insert costing O(log n), so the
/// timeline is never re-sorted and is always ready to draw.
/// </para>
/// <para>
/// A window such as "the last 15 minutes" is answered by the tree's range query, which only
/// enters subtrees that can hold timestamps in the window: O(log n + k) for k points. (Part 2
/// used a <see cref="SortedDictionary{TKey,TValue}"/> here and walked it from the oldest point
/// to find the window, which was a linear scan.)
/// </para>
/// <para>
/// Readings stamped the same instant are both kept under one key. Each device keeps its most
/// recent <c>capacity</c> points; trimming removes the oldest, the leftmost value in the tree.
/// At startup the trees are filled from the SQLite archive (<see cref="Preload"/>), so the
/// history survives a restart.
/// </para>
/// </remarks>
public sealed class TimelineStore(int capacity = TimelineStore.DefaultCapacity)
{
    /// <summary>About two days per sensor at one reading every 3 seconds.</summary>
    public const int DefaultCapacity = 50_000;

    // Preloading inserts in chunks, releasing the lock between them, so live readings and
    // queries are never held up for the whole load.
    private const int PreloadChunk = 2_000;

    // Each method is timed this many times and the fastest run is reported, so one cold run
    // (JIT, cache, a garbage collection) does not decide the comparison.
    private const int TimingRuns = 5;

    private readonly Dictionary<string, AvlTree<DateTimeOffset, double>> _series =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();

    public void Add(string macAddress, DateTimeOffset at, double value)
    {
        lock (_gate)
        {
            if (!_series.TryGetValue(macAddress, out var series))
            {
                series = new AvlTree<DateTimeOffset, double>();
                _series[macAddress] = series;
            }

            series.Add(at, value);
            while (series.Count > capacity) series.TryRemoveOldest(out _, out _);
        }
    }

    /// <summary>Adds archived readings to a device's tree. Returns how many were added.</summary>
    public int Preload(string macAddress, IEnumerable<TimelinePoint> points)
    {
        var added = 0;
        foreach (var chunk in points.Chunk(PreloadChunk))
        {
            lock (_gate)
            {
                if (!_series.TryGetValue(macAddress, out var series))
                {
                    series = new AvlTree<DateTimeOffset, double>();
                    _series[macAddress] = series;
                }

                foreach (var point in chunk) series.Add(point.At, point.Value);
                while (series.Count > capacity) series.TryRemoveOldest(out _, out _);
            }
            added += chunk.Length;
        }
        return added;
    }

    /// <summary>
    /// The historical telemetry log: every reading for a device between <paramref name="from"/>
    /// and <paramref name="to"/>, found by the tree's range query, with a page of them, their
    /// min, max and mean, and the same window found by a linear scan for comparison.
    /// </summary>
    public HistoryQueryResult Query(string macAddress, DateTimeOffset from, DateTimeOffset to, int offset = 0, int limit = 500)
    {
        lock (_gate)
        {
            if (!_series.TryGetValue(macAddress, out var series)) return HistoryQueryResult.Empty;

            var clock = new Stopwatch();
            var found = series.RangeQuery(from, to);
            var treeMicros = double.MaxValue;
            for (var run = 0; run < TimingRuns; run++)
            {
                clock.Restart();
                series.RangeQuery(from, to);
                treeMicros = Math.Min(treeMicros, clock.Elapsed.TotalMicroseconds);
            }

            // The comparison: the same readings as a flat array, every one checked against the
            // window and the matches collected, so both methods produce the same output.
            // Copying the readings out is not timed, only the scan itself.
            var flat = series.InOrder().ToArray();
            var scanMatches = 0;
            var scanMicros = double.MaxValue;
            for (var run = 0; run < TimingRuns; run++)
            {
                clock.Restart();
                var scanned = new List<KeyValuePair<DateTimeOffset, double>>();
                foreach (var reading in flat)
                {
                    if (reading.Key >= from && reading.Key <= to) scanned.Add(reading);
                }
                scanMicros = Math.Min(scanMicros, clock.Elapsed.TotalMicroseconds);
                scanMatches = scanned.Count;
            }

            double? min = null, max = null, sum = 0;
            foreach (var item in found.Items)
            {
                min = min is null ? item.Value : Math.Min(min.Value, item.Value);
                max = max is null ? item.Value : Math.Max(max.Value, item.Value);
                sum += item.Value;
            }

            var page = found.Items
                .Skip(Math.Max(0, offset))
                .Take(Math.Max(0, limit))
                .Select(item => new TimelinePoint(item.Key, item.Value))
                .ToList();

            return new HistoryQueryResult(
                found.Items.Count, page, min, max,
                found.Items.Count == 0 ? null : sum / found.Items.Count,
                found.Stats, treeMicros, flat.Length, scanMatches, scanMicros, series.Count);
        }
    }

    /// <summary>Points between <paramref name="from"/> and <paramref name="to"/>, oldest first.</summary>
    public IReadOnlyList<TimelinePoint> Range(string macAddress, DateTimeOffset from, DateTimeOffset to) =>
        Range(macAddress, from, to, out _);

    /// <summary>
    /// Points between <paramref name="from"/> and <paramref name="to"/>, oldest first, and what
    /// the tree search cost.
    /// </summary>
    public IReadOnlyList<TimelinePoint> Range(string macAddress, DateTimeOffset from, DateTimeOffset to, out TreeQueryStats stats)
    {
        lock (_gate)
        {
            if (!_series.TryGetValue(macAddress, out var series))
            {
                stats = default;
                return [];
            }

            var result = series.RangeQuery(from, to);
            stats = result.Stats;
            return result.Items.Select(item => new TimelinePoint(item.Key, item.Value)).ToList();
        }
    }

    public int Count(string macAddress)
    {
        lock (_gate) return _series.TryGetValue(macAddress, out var series) ? series.Count : 0;
    }

    public void Forget(string macAddress)
    {
        lock (_gate) _series.Remove(macAddress);
    }
}
