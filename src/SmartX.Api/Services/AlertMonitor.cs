namespace SmartX.Api.Services;

/// <summary>
/// Re-evaluates every node every two seconds and passes the result through the alert sets.
/// </summary>
/// <remarks>
/// A disconnect cannot be detected when a packet arrives, because a disconnected node sends
/// none. Something has to look on a clock, and this is it.
/// </remarks>
public sealed class AlertMonitor(StreamHub hub, ILogger<AlertMonitor> logger) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);

        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    foreach (var alert in hub.Evaluate())
                    {
                        logger.LogInformation("Alert: {Kind} on {Device} — {Message}.", alert.Kind, alert.DisplayName, alert.Message);
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // One failed evaluation is skipped; the next tick tries again.
                    logger.LogError(ex, "Alert evaluation failed.");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }
}
