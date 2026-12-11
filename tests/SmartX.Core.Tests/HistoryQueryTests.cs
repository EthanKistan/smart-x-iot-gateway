using SmartX.Core.Streaming;

namespace SmartX.Core.Tests;

public class HistoryQueryTests
{
    private const string Mac = "A4:CF:12:0B:11:01";

    // 14:00 operator time (UTC+2) is 12:00 UTC.
    private static readonly DateTimeOffset Noon = new(2026, 11, 13, 12, 0, 0, TimeSpan.Zero);

    private static TimelineStore DayOfReadings()
    {
        var store = new TimelineStore();
        // A reading every 3 s from 00:00 to 24:00 UTC, valued by its index.
        var points = Enumerable.Range(0, 28_800)
            .Select(i => new TimelinePoint(Noon.AddHours(-12).AddSeconds(i * 3), i));
        store.Preload(Mac, points);
        return store;
    }

    [Fact]
    public void Two_hour_window_returns_every_reading_in_it_with_its_summary()
    {
        var store = DayOfReadings();

        var result = store.Query(Mac, Noon, Noon.AddHours(2), limit: 10_000);

        Assert.Equal(2_401, result.Total);
        Assert.Equal(2_401, result.Points.Count);
        Assert.Equal(Noon, result.Points[0].At);
        Assert.Equal(Noon.AddHours(2), result.Points[^1].At);
        Assert.Equal(14_400, result.Min);
        Assert.Equal(16_800, result.Max);
        Assert.Equal(15_600, result.Average);
    }

    [Fact]
    public void Paging_returns_the_requested_slice_but_summarises_the_whole_window()
    {
        var store = DayOfReadings();

        var page = store.Query(Mac, Noon, Noon.AddHours(2), offset: 100, limit: 50);

        Assert.Equal(2_401, page.Total);
        Assert.Equal(50, page.Points.Count);
        Assert.Equal(14_500, page.Points[0].Value);
        Assert.Equal(16_800, page.Max);
    }

    [Fact]
    public void Scan_checks_every_reading_and_agrees_with_the_tree()
    {
        var store = DayOfReadings();

        var result = store.Query(Mac, Noon, Noon.AddMinutes(5));

        Assert.Equal(28_800, result.ScanChecked);
        Assert.Equal(result.Total, result.ScanMatched);
        Assert.True(result.Tree.NodesVisited < 200, $"Tree visited {result.Tree.NodesVisited} nodes.");
        Assert.Equal(28_800, result.StoredPoints);
    }

    [Fact]
    public void Preload_and_live_readings_merge_in_time_order()
    {
        var store = new TimelineStore();
        store.Add(Mac, Noon.AddSeconds(30), 3); // Live, arrived before the archive finished.
        store.Preload(Mac, [new TimelinePoint(Noon, 1), new TimelinePoint(Noon.AddSeconds(10), 2)]);

        var result = store.Query(Mac, Noon, Noon.AddMinutes(1));

        Assert.Equal([1d, 2, 3], result.Points.Select(p => p.Value));
    }

    [Fact]
    public void Preload_respects_the_capacity()
    {
        var store = new TimelineStore(capacity: 1_000);
        store.Preload(Mac, Enumerable.Range(0, 5_000).Select(i => new TimelinePoint(Noon.AddSeconds(i), i)));

        Assert.Equal(1_000, store.Count(Mac));
        Assert.Equal(4_000, store.Query(Mac, Noon, Noon.AddHours(2), limit: 1).Points[0].Value);
    }

    [Fact]
    public void Unknown_device_or_empty_window_returns_nothing()
    {
        var store = DayOfReadings();

        Assert.Equal(0, store.Query("00:00:00:00:00:00", Noon, Noon.AddHours(1)).Total);
        var empty = store.Query(Mac, Noon.AddDays(5), Noon.AddDays(6));
        Assert.Equal(0, empty.Total);
        Assert.Null(empty.Min);
        Assert.Null(empty.Average);
    }

    [Theory]
    [InlineData("2026-11-13T14:00", 12)]          // No offset: operator time, UTC+2.
    [InlineData("2026-11-13T14:00:00", 12)]
    [InlineData("2026-11-13T14:00:00Z", 14)]      // Z: already UTC.
    [InlineData("2026-11-13T14:00:00+00:00", 14)]
    [InlineData("2026-11-13T14:00:00+02:00", 12)]
    public void Operator_time_reads_bare_times_as_south_african(string text, int utcHour)
    {
        Assert.True(OperatorTime.TryParse(text, out var value));
        Assert.Equal(utcHour, value.UtcDateTime.Hour);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("half past two")]
    [InlineData("2026-13-45T99:00")]
    public void Operator_time_rejects_what_is_not_a_time(string? text)
    {
        Assert.False(OperatorTime.TryParse(text, out _));
    }
}
