using SmartX.Api.Services;

namespace SmartX.Api.Data;

/// <summary>
/// Drains the telemetry buffer to SQLite on a fixed interval, saves every node's scoring state
/// on a slower one, and does both again on shutdown so a clean stop loses nothing.
/// </summary>
public sealed class TelemetryArchiveWriter(
    GatewayStore store, SensorRegistry registry, ILogger<TelemetryArchiveWriter> logger)
    : BackgroundService
{
    private static readonly TimeSpan FlushInterval = TimeSpan.FromSeconds(2);

    // Scores change on every reading but only need to survive a restart, so every tenth flush.
    private const int ScoreSaveEveryTicks = 5;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(FlushInterval);
        var written = 0L;
        var ticks = 0;

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                written += await store.FlushAsync(stoppingToken);

                if (++ticks % ScoreSaveEveryTicks == 0)
                {
                    await SaveScoresAsync(stoppingToken);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }

        var remaining = await store.FlushAsync(CancellationToken.None);
        var scores = await SaveScoresAsync(CancellationToken.None);
        logger.LogInformation(
            "Telemetry archive writer stopped after {Written} rows, {Remaining} flushed and {Scores} node scores saved on shutdown.",
            written, remaining, scores);
    }

    private async Task<int> SaveScoresAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await registry.SaveScoresAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // A missed save costs at most ten seconds of score history; it must not stop the loop.
            logger.LogError(ex, "Could not save node integrity scores.");
            return 0;
        }
    }
}
