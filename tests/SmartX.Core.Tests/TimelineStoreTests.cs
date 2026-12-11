using SmartX.Core.Streaming;

namespace SmartX.Core.Tests;

public class TimelineStoreTests
{
    private const string Mac = "A4:CF:12:0B:22:01";
    private static readonly DateTimeOffset T0 = new(2026, 11, 13, 14, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Out_of_order_readings_come_back_sorted()
    {
        var store = new TimelineStore();
        store.Add(Mac, T0.AddSeconds(20), 3);
        store.Add(Mac, T0, 1);
        store.Add(Mac, T0.AddSeconds(10), 2);

        Assert.Equal([1d, 2, 3], store.Range(Mac, T0, T0.AddMinutes(1)).Select(p => p.Value));
    }

    [Fact]
    public void Same_instant_readings_are_both_kept()
    {
        var store = new TimelineStore();
        store.Add(Mac, T0, 1);
        store.Add(Mac, T0, 2);

        Assert.Equal(2, store.Count(Mac));
        Assert.Equal([1d, 2], store.Range(Mac, T0, T0).Select(p => p.Value));
    }

    [Fact]
    public void Capacity_drops_the_oldest_points()
    {
        var store = new TimelineStore(capacity: 100);
        for (var i = 0; i < 250; i++) store.Add(Mac, T0.AddSeconds(i), i);

        var points = store.Range(Mac, T0, T0.AddHours(1));
        Assert.Equal(100, points.Count);
        Assert.Equal(150, points[0].Value);
        Assert.Equal(249, points[^1].Value);
    }

    [Fact]
    public void Range_reports_tree_stats_and_unknown_devices_return_nothing()
    {
        var store = new TimelineStore();
        for (var i = 0; i < 1_500; i++) store.Add(Mac, T0.AddSeconds(i * 3), i);

        var points = store.Range(Mac, T0.AddMinutes(30), T0.AddMinutes(35), out var stats);

        Assert.Equal(101, points.Count);
        Assert.Equal(101, stats.Returned);
        Assert.True(stats.NodesVisited < 1_500 / 4);
        Assert.Empty(store.Range("00:00:00:00:00:00", T0, T0.AddHours(1)));
    }
}
