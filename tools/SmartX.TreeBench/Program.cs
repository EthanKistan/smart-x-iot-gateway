// Tree versus linear scan for Smart-X's historical telemetry log.
//
// Builds one sensor's history at several sizes (a reading every 3 s), then answers the same
// time windows two ways: the AVL tree's range query, and a scan of the same readings held in a
// flat array. Both collect their matches, so they produce identical output. Each query runs
// many times and the median is reported, after a warm-up so JIT compilation is not counted.
//
//   dotnet run -c Release --project tools/SmartX.TreeBench

using System.Diagnostics;
using System.Globalization;
using SmartX.Core.Trees;

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

var start = new DateTimeOffset(2026, 11, 13, 0, 0, 0, TimeSpan.Zero);
int[] sizes = [1_000, 10_000, 100_000, 1_000_000];
(string Name, TimeSpan Length)[] windows =
[
    ("5 min", TimeSpan.FromMinutes(5)),
    ("2 h", TimeSpan.FromHours(2)),
];

Console.WriteLine("| Readings stored | Window | Matches | Tree: nodes visited | Tree height | Tree (µs) | Scan: readings checked | Scan (µs) | Tree is faster by |");
Console.WriteLine("|---:|---|---:|---:|---:|---:|---:|---:|---:|");

foreach (var size in sizes)
{
    var tree = new AvlTree<DateTimeOffset, double>();
    var flat = new KeyValuePair<DateTimeOffset, double>[size];
    for (var i = 0; i < size; i++)
    {
        var at = start.AddSeconds(i * 3);
        tree.Add(at, i);
        flat[i] = new(at, i);
    }

    foreach (var (name, length) in windows)
    {
        // A window in the middle of the stored history, clipped to it for the small sizes.
        var span = TimeSpan.FromSeconds(size * 3.0);
        var from = start + span / 2 - length / 2;
        if (from < start) from = start;
        var to = from + length;

        var treeResult = tree.RangeQuery(from, to);
        var treeTime = Median(() => tree.RangeQuery(from, to).Items.Count);
        var scanTime = Median(() => Scan(flat, from, to).Count);

        Console.WriteLine(
            $"| {size:N0} | {name} | {treeResult.Stats.Returned:N0} | {treeResult.Stats.NodesVisited:N0} | {treeResult.Stats.Height} " +
            $"| {treeTime:N1} | {size:N0} | {scanTime:N1} | {scanTime / treeTime:0.#}× |");
    }
}

static List<KeyValuePair<DateTimeOffset, double>> Scan(KeyValuePair<DateTimeOffset, double>[] readings, DateTimeOffset from, DateTimeOffset to)
{
    var matches = new List<KeyValuePair<DateTimeOffset, double>>();
    foreach (var reading in readings)
    {
        if (reading.Key >= from && reading.Key <= to) matches.Add(reading);
    }
    return matches;
}

static double Median(Func<int> query)
{
    for (var i = 0; i < 20; i++) query(); // Warm-up.

    var runs = new double[101];
    var clock = new Stopwatch();
    for (var i = 0; i < runs.Length; i++)
    {
        clock.Restart();
        query();
        runs[i] = clock.Elapsed.TotalMicroseconds;
    }
    Array.Sort(runs);
    return runs[runs.Length / 2];
}
