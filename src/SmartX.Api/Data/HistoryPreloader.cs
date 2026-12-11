using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using SmartX.Api.Services;
using SmartX.Core.Streaming;

namespace SmartX.Api.Data;

/// <summary>Where the startup history load has got to, for the history endpoint to report.</summary>
public sealed class HistoryLoadStatus
{
    private volatile bool _complete;

    /// <summary>Archive rows with an id at or below this were loaded; later ones arrived live.</summary>
    public long CutoffId { get; set; }

    public bool Complete => _complete;
    public int RowsLoaded { get; private set; }
    public int DevicesLoaded { get; private set; }
    public double Seconds { get; private set; }
    public string? Error { get; private set; }

    internal void Progress(int rows) { RowsLoaded += rows; DevicesLoaded++; }
    internal void Finish(double seconds) { Seconds = seconds; _complete = true; }
    internal void Fail(string error) { Error = error; _complete = true; }
}

/// <summary>
/// Fills every sensor's history tree from the SQLite archive in the background, so the API
/// starts serving at once and the history log reaches back past this run.
/// </summary>
/// <remarks>
/// The cut-off id is read during startup, before the simulator or any device can post. Rows up
/// to it are loaded from the archive; anything newer reaches the tree live through
/// <see cref="SensorRegistry.Ingested"/>. So no reading is added twice, whichever order the
/// two happen in, and the tree sorts them by timestamp either way.
/// </remarks>
public sealed class HistoryPreloader(
    GatewayStore store, SensorRegistry registry, StreamHub stream, ILogger<HistoryPreloader> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var status = stream.HistoryLoad;
        var clock = Stopwatch.StartNew();

        try
        {
            foreach (var profile in registry.Profiles)
            {
                var points = await store.LoadHistoryAsync(
                    profile.MacAddress, status.CutoffId, TimelineStore.DefaultCapacity, stoppingToken);
                status.Progress(stream.Timelines.Preload(profile.MacAddress, points));
            }

            // Run the query path a few times so the first operator's timings are not JIT time.
            if (registry.Profiles.FirstOrDefault() is { } first)
            {
                var now = DateTimeOffset.UtcNow;
                for (var i = 0; i < 40; i++) stream.Timelines.Query(first.MacAddress, now.AddHours(-2), now, limit: 1);
            }

            status.Finish(clock.Elapsed.TotalSeconds);
            logger.LogInformation(
                "Loaded {Rows} archived readings for {Devices} devices into the history trees in {Seconds:0.0}s.",
                status.RowsLoaded, status.DevicesLoaded, status.Seconds);
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
        catch (Exception ex) when (ex is DbUpdateException or Microsoft.Data.Sqlite.SqliteException or InvalidOperationException)
        {
            // Live readings still reach the trees, so the history log keeps working; it just
            // starts from this run.
            status.Fail("The archive could not be read, so history starts from this run.");
            logger.LogError(ex, "Could not load the telemetry archive into the history trees.");
        }
    }
}
