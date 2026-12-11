using SmartX.Api.Data;
using SmartX.Core.Collections;
using SmartX.Core.Contracts;
using SmartX.Core.Insights;
using SmartX.Core.Models;
using SmartX.Core.Streaming;

namespace SmartX.Api.Services;

/// <summary>
/// The Real-Time Command Stream's shared state: per-device timelines, the active alert sets,
/// the recent alert feed, and the action predictor. One instance for the gateway.
/// </summary>
public sealed class StreamHub
{
    private static readonly TimeSpan RepeatWindow = TimeSpan.FromMinutes(10);
    // Critical faults only: a 3σ outlier now and then is ordinary noise, but five readings past
    // the envelope or beyond 4.5σ in ten minutes is a node that is actually misbehaving.
    private const int RepeatThreshold = 5;

    private readonly SensorRegistry _registry;
    private readonly TelemetryRingBuffer<StreamAlert> _feed = new(100);

    // Fault alerts per node within the repeat window, oldest at the front of each queue.
    private readonly Dictionary<string, Queue<DateTimeOffset>> _faultTimes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();

    public StreamHub(SensorRegistry registry)
    {
        _registry = registry;

        // Every scored reading, from any path, lands on its node's timeline.
        registry.Ingested += reading => Timelines.Add(reading.Profile.MacAddress, reading.CapturedAt, reading.Value);
    }

    /// <summary>Each node's history in an AVL tree: the live timeline and the historical log.</summary>
    public TimelineStore Timelines { get; } = new();

    /// <summary>How far the startup load of archived history into <see cref="Timelines"/> has got.</summary>
    public HistoryLoadStatus HistoryLoad { get; } = new();
    public AlertTracker Alerts { get; } = new();
    public ActionPredictor Predictor { get; } = new();

    /// <summary>Feeds the latest grid through the alert sets and keeps whatever they raise.</summary>
    public IReadOnlyList<StreamAlert> Evaluate()
    {
        var grid = _registry.BuildPulseGrid();
        var raised = Alerts.Update(
            grid.Devices.Select(d => new NodeCondition(d.MacAddress, d.DisplayName, d.State, d.Headline)),
            DateTimeOffset.UtcNow);

        lock (_gate)
        {
            foreach (var alert in raised)
            {
                _feed.Add(alert);

                if (alert.Kind != AlertKind.Fault || alert.State != HealthState.Critical) continue;
                if (!_faultTimes.TryGetValue(alert.MacAddress, out var times))
                {
                    times = new Queue<DateTimeOffset>();
                    _faultTimes[alert.MacAddress] = times;
                }
                times.Enqueue(alert.At);
            }
        }

        return raised;
    }

    public IReadOnlyList<StreamAlert> RecentAlerts(int max)
    {
        lock (_gate) return _feed.SnapshotNewestFirst(max);
    }

    /// <summary>The nodes alerting right now, as context for learning and suggesting actions.</summary>
    public IReadOnlyList<AlertContext> AlertingNow()
    {
        var macs = Alerts.Disconnected().Concat(Alerts.Faulted()).Distinct(StringComparer.OrdinalIgnoreCase);
        return macs
            .Select(mac => _registry.TryGet(mac, out var profile) ? new AlertContext(mac, profile.DisplayName) : default)
            .Where(c => c.MacAddress is not null)
            .ToList();
    }

    /// <summary>
    /// Automated insights about devices worth a look before anyone searches for them: nodes on
    /// course to leave their envelope soon, nodes that keep faulting, and nodes gone silent.
    /// </summary>
    public IReadOnlyList<InsightDto> Insights(int max)
    {
        var insights = new List<InsightDto>();
        var now = DateTimeOffset.UtcNow;

        foreach (var profile in _registry.Profiles)
        {
            if (profile.Category == SensorCategory.Actuator) continue;

            var recent = _registry.RecentReadings(profile.MacAddress, 20);
            var forecast = TrendForecaster.Forecast(recent, profile.ExpectedMin, profile.ExpectedMax);

            if (forecast?.SecondsToBreach is { } seconds && seconds <= 120)
            {
                insights.Add(new InsightDto(
                    profile.MacAddress, profile.DisplayName, InsightKind.Forecast,
                    $"Trending {(forecast.HeadingUp ? "up" : "down")} at {Math.Abs(forecast.SlopePerSecond):0.##} {profile.Unit}/s — " +
                    $"projected to leave its {profile.ExpectedMin:0.##}–{profile.ExpectedMax:0.##} {profile.Unit} envelope in about {seconds:0} s.",
                    Math.Round(1d - seconds / 120d, 2)));
            }
        }

        lock (_gate)
        {
            foreach (var (mac, times) in _faultTimes)
            {
                while (times.Count > 0 && now - times.Peek() > RepeatWindow) times.Dequeue();
                if (times.Count < RepeatThreshold || !_registry.TryGet(mac, out var profile)) continue;

                insights.Add(new InsightDto(
                    mac, profile.DisplayName, InsightKind.RepeatOffender,
                    $"{times.Count} critical faults in the last {RepeatWindow.TotalMinutes:0} minutes — likely a hardware or calibration problem rather than real readings.",
                    Math.Min(0.95, 0.4 + times.Count * 0.1)));
            }
        }

        foreach (var mac in Alerts.Disconnected())
        {
            if (!_registry.TryGet(mac, out var profile)) continue;
            insights.Add(new InsightDto(
                mac, profile.DisplayName, InsightKind.Disconnected,
                "Dropped off the mesh. Check its power and uplink; telemetry from it will resume when it reconnects.",
                0.9));
        }

        return insights.OrderByDescending(i => i.Urgency).Take(max).ToList();
    }

    public void Forget(string macAddress)
    {
        Timelines.Forget(macAddress);
        Alerts.Forget(macAddress);
        lock (_gate) _faultTimes.Remove(macAddress);
    }
}
