using System.Globalization;
using System.Numerics;
using SmartX.Core.Collections;
using SmartX.Core.Models;
using SmartX.Core.Telemetry;

namespace SmartX.Core.Engagement;

/// <summary>
/// Scoring engine behind the pulse grid. Produces a severity in [0,1] that the UI turns into
/// colour and sweep rate, plus the per-device score, streak and tier the operator sees.
/// </summary>
public sealed class SignalIntegrityEngine
{
    public const int WindowSize = 60;
    private const double DriftThreshold = 1.8;
    private const double AnomalyThreshold = 3.0;
    private const double CriticalThreshold = 4.5;
    private const double OfflineAfterSeconds = 25d;

    /// <summary>
    /// How long an anomaly keeps its tile raised after the reading that caused it. A spike is
    /// one reading, about a second long; without a hold it would be gone before the next grid
    /// refresh and the operator would never see it.
    /// </summary>
    public const double AlertHoldSeconds = 20d;

    private sealed class DeviceState
    {
        public TelemetryRingBuffer<SensorReading> Window { get; } = new(WindowSize);
        public double Score { get; set; } = 100d;
        public int CleanStreak { get; set; }
        public int BestStreak { get; set; }
        public int AnomalyCount { get; set; }
        public long TotalPackets { get; set; }
        public DateTimeOffset LastSeen { get; set; } = DateTimeOffset.MinValue;
        public double LastZScore { get; set; }
        public bool LastWasBreach { get; set; }

        // The most recent anomaly, held for AlertHoldSeconds after it happened.
        public DateTimeOffset AlertAt { get; set; } = DateTimeOffset.MinValue;
        public double AlertZScore { get; set; }
        public bool AlertWasBreach { get; set; }
    }

    private readonly Dictionary<string, DeviceState> _states = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();

    /// <summary>
    /// Folds one reading into the device's rolling state. Returns the anomaly it scored, or
    /// null for a clean reading, so the caller can keep a history of what went wrong.
    /// </summary>
    public IntegrityEvent? Observe(SensorProfile profile, SensorReading reading)
    {
        ArgumentNullException.ThrowIfNull(profile);

        lock (_gate)
        {
            var state = GetOrCreate(profile.MacAddress);

            // Score against the window as it stood before this reading, otherwise a spike
            // partly explains itself away by widening the deviation it is measured against.
            var (mean, stdDev) = Statistics(state.Window);
            var z = stdDev > 1e-9 ? Math.Abs(reading.Value - mean) / stdDev : 0d;

            var outOfEnvelope = reading.Value < profile.ExpectedMin || reading.Value > profile.ExpectedMax;
            var isAnomaly = outOfEnvelope || z >= AnomalyThreshold;

            state.Window.Add(reading);
            state.TotalPackets++;
            // A late, out-of-order reading must not make a node that has since reported look silent.
            if (reading.CapturedAt > state.LastSeen) state.LastSeen = reading.CapturedAt;
            state.LastZScore = state.Window.Count < 5 ? 0d : z;
            state.LastWasBreach = outOfEnvelope;

            if (isAnomaly && state.Window.Count >= 5)
            {
                state.AnomalyCount++;
                state.CleanStreak = 0;
                // An envelope breach is unambiguous, so it costs more than a statistical outlier.
                state.Score = Math.Max(0d, state.Score - (outOfEnvelope ? 9d : 4d));

                state.AlertAt = reading.CapturedAt;
                state.AlertZScore = z;
                state.AlertWasBreach = outOfEnvelope;

                return new IntegrityEvent(profile.MacAddress, reading.CapturedAt, reading.Value,
                    Math.Round(z, 2), outOfEnvelope, Math.Round(state.Score, 1));
            }

            state.CleanStreak++;
            if (state.CleanStreak > state.BestStreak) state.BestStreak = state.CleanStreak;
            // Recovery is far slower than damage, so a flaky node has to earn its score back.
            state.Score = Math.Min(100d, state.Score + 0.35d);
            return null;
        }
    }

    /// <summary>
    /// Numeric packets. CreateSaturating converts through generic math, so nothing is boxed.
    /// </summary>
    public IntegrityEvent? Observe<T>(SensorProfile profile, TelemetryPacket<T> packet) where T : struct, INumber<T>
    {
        ArgumentNullException.ThrowIfNull(packet);
        return Observe(profile, new SensorReading(double.CreateSaturating(packet.Payload), profile.Unit, packet.CapturedAt));
    }

    /// <summary>Actuator path: a valve or relay state is scored as 1 / 0.</summary>
    public IntegrityEvent? ObserveState(SensorProfile profile, TelemetryPacket<bool> packet)
    {
        ArgumentNullException.ThrowIfNull(packet);
        return Observe(profile, new SensorReading(packet.Payload ? 1d : 0d, profile.Unit, packet.CapturedAt));
    }

    public DeviceHealthSnapshot Snapshot(SensorProfile profile, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(profile);

        lock (_gate)
        {
            var state = GetOrCreate(profile.MacAddress);
            var (mean, stdDev) = Statistics(state.Window);
            var hasData = state.Window.Count > 0;
            state.Window.TryPeekNewest(out var newest);

            var secondsSince = state.LastSeen == DateTimeOffset.MinValue
                ? double.PositiveInfinity
                : (now - state.LastSeen).TotalSeconds;

            var alertAge = state.AlertAt == DateTimeOffset.MinValue
                ? double.PositiveInfinity
                : (now - state.AlertAt).TotalSeconds;
            var alertHeld = alertAge <= AlertHoldSeconds;

            // "Has it ever reported", not "is the window non-empty": a node whose window was just
            // cleared by a rebaseline is still reporting, and must not read as disconnected.
            var everReported = state.LastSeen != DateTimeOffset.MinValue;
            var live = Classify(state.LastWasBreach, state.LastZScore, secondsSince, everReported);
            var shown = live;
            var z = state.LastZScore;
            var breach = state.LastWasBreach;

            // Hold a recent anomaly on screen until it has had time to be seen, but never let
            // it mask a node that has since gone silent.
            if (alertHeld && live != HealthState.Offline)
            {
                var held = Classify(state.AlertWasBreach, state.AlertZScore, 0d, hasData: true);
                if (held > live)
                {
                    shown = held;
                    z = state.AlertZScore;
                    breach = state.AlertWasBreach;
                }
                else
                {
                    alertHeld = false;
                }
            }
            else
            {
                alertHeld = false;
            }

            var severity = SeverityOf(shown, z);

            return new DeviceHealthSnapshot
            {
                MacAddress = profile.MacAddress,
                DisplayName = profile.DisplayName,
                Location = profile.Location,
                Category = profile.Category,
                Unit = profile.Unit,
                Metric = profile.Metric,
                LatestValue = hasData ? newest.Value : 0d,
                RollingMean = mean,
                RollingStdDev = stdDev,
                ZScore = z,
                State = shown,
                Severity = severity,
                PulsePeriodMs = PulsePeriod(severity),
                // A node that has never reported has earned nothing, so don't hand it the
                // optimistic starting score.
                SignalIntegrityScore = state.TotalPackets == 0 ? 0d : Math.Round(state.Score, 1),
                Tier = state.TotalPackets == 0 ? IntegrityTier.Unrated : TierFor(state.Score, state.BestStreak),
                CleanStreak = state.CleanStreak,
                BestStreak = state.BestStreak,
                TotalPackets = state.TotalPackets,
                AnomalyCount = state.AnomalyCount,
                LastSeen = state.LastSeen,
                SecondsSinceLastSeen = double.IsInfinity(secondsSince) ? -1d : Math.Round(secondsSince, 1),
                AlertAgeSeconds = alertHeld ? Math.Round(alertAge, 0) : null,
                Sparkline = state.Window.ToArray().Select(r => r.Value).ToArray(),
                Headline = Headline(shown, z, breach, secondsSince, alertHeld ? alertAge : null, profile)
            };
        }
    }

    public void Forget(string macAddress)
    {
        lock (_gate) _states.Remove(macAddress);
    }

    /// <summary>
    /// Starts a node's baseline again, after an operator has deliberately changed what it does.
    /// </summary>
    /// <remarks>
    /// Switching a pump off takes its draw from about 800 W to zero. Scored against the old
    /// window that is a fifteen-sigma "spike", and it would cost the node its score and raise a
    /// critical alert for something the operator just asked for. Clearing the window and any
    /// held alert lets the new normal establish itself; the score and streaks are kept.
    /// </remarks>
    public void Rebaseline(string macAddress)
    {
        lock (_gate)
        {
            if (!_states.TryGetValue(macAddress, out var state)) return;
            state.Window.Clear();
            state.LastZScore = 0d;
            state.LastWasBreach = false;
            state.AlertAt = DateTimeOffset.MinValue;
        }
    }

    /// <summary>
    /// Newest-first copy of a node's rolling window. The engine's window is the only one the
    /// gateway keeps, so readers go through here and share its lock rather than a second copy.
    /// </summary>
    public SensorReading[] RecentReadings(string macAddress, int max)
    {
        lock (_gate)
        {
            return _states.TryGetValue(macAddress, out var state) ? state.Window.SnapshotNewestFirst(max) : [];
        }
    }

    /// <summary>The node's most recent reading, if it has reported at all.</summary>
    public bool TryGetLatest(string macAddress, out SensorReading reading)
    {
        lock (_gate)
        {
            if (_states.TryGetValue(macAddress, out var state)) return state.Window.TryPeekNewest(out reading);
            reading = default;
            return false;
        }
    }

    /// <summary>Copies out every node's durable scoring state, for the periodic save.</summary>
    public IReadOnlyList<IntegrityStateSnapshot> ExportStates()
    {
        lock (_gate)
        {
            return _states
                .Where(kv => kv.Value.TotalPackets > 0)
                .Select(kv => new IntegrityStateSnapshot(
                    kv.Key, kv.Value.Score, kv.Value.CleanStreak, kv.Value.BestStreak,
                    kv.Value.AnomalyCount, kv.Value.TotalPackets, kv.Value.LastSeen))
                .ToList();
        }
    }

    /// <summary>
    /// Puts a saved state back after a restart, with the node's last readings so the rolling
    /// statistics have a baseline straight away instead of rebuilding one from nothing.
    /// </summary>
    public void Restore(IntegrityStateSnapshot saved, IEnumerable<SensorReading> recentOldestFirst)
    {
        ArgumentNullException.ThrowIfNull(saved);
        ArgumentNullException.ThrowIfNull(recentOldestFirst);

        lock (_gate)
        {
            var state = GetOrCreate(saved.MacAddress);
            state.Score = Math.Clamp(saved.Score, 0d, 100d);
            state.CleanStreak = saved.CleanStreak;
            state.BestStreak = saved.BestStreak;
            state.AnomalyCount = saved.AnomalyCount;
            state.TotalPackets = saved.TotalPackets;
            state.LastSeen = saved.LastSeen;
            state.Window.Clear();
            state.Window.AddRange(recentOldestFirst);
        }
    }

    private DeviceState GetOrCreate(string mac)
    {
        if (!_states.TryGetValue(mac, out var state))
        {
            state = new DeviceState();
            _states[mac] = state;
        }
        return state;
    }

    private static HealthState Classify(bool breach, double z, double secondsSince, bool hasData)
    {
        if (!hasData || secondsSince > OfflineAfterSeconds) return HealthState.Offline;
        if (breach || z >= CriticalThreshold) return HealthState.Critical;
        if (z >= AnomalyThreshold) return HealthState.Anomalous;
        if (z >= DriftThreshold) return HealthState.Drifting;
        return HealthState.Nominal;
    }

    private static double SeverityOf(HealthState state, double z) => state switch
    {
        HealthState.Nominal => Math.Clamp(z / (DriftThreshold * 3d), 0d, 0.15d),
        HealthState.Drifting => 0.35d,
        HealthState.Anomalous => 0.65d,
        HealthState.Critical => Math.Clamp(0.8d + z / 40d, 0.8d, 1d),
        _ => 0.5d
    };

    // Severity to animation period: 2.4s when calm, 450ms at the worst.
    private static int PulsePeriod(double severity) => (int)Math.Round(2400d - (severity * 1950d));

    private static IntegrityTier TierFor(double score, int bestStreak) => score switch
    {
        >= 95d when bestStreak >= 120 => IntegrityTier.Platinum,
        >= 88d => IntegrityTier.Gold,
        >= 72d => IntegrityTier.Silver,
        >= 50d => IntegrityTier.Bronze,
        _ => IntegrityTier.Unrated
    };

    private static string Headline(
        HealthState state, double z, bool breach, double secondsSince, double? alertAge, SensorProfile profile)
    {
        var culture = CultureInfo.InvariantCulture;
        var text = state switch
        {
            HealthState.Offline => double.IsInfinity(secondsSince)
                ? "No telemetry received yet"
                : string.Create(culture, $"Silent for {secondsSince:0}s"),
            HealthState.Critical when breach => string.Create(culture,
                $"Outside operating envelope {profile.ExpectedMin:0.##}-{profile.ExpectedMax:0.##} {profile.Unit}"),
            HealthState.Critical => string.Create(culture, $"{z:0.0}σ from rolling mean"),
            HealthState.Anomalous => string.Create(culture, $"Spike at {z:0.0}σ"),
            HealthState.Drifting => string.Create(culture, $"Drifting, {z:0.0}σ off baseline"),
            _ => "Tracking baseline"
        };

        return alertAge is { } age ? string.Create(culture, $"{text}, {age:0}s ago") : text;
    }

    private static (double Mean, double StdDev) Statistics(TelemetryRingBuffer<SensorReading> window)
    {
        if (window.Count == 0) return (0d, 0d);

        var sum = 0d;
        foreach (var reading in window) sum += reading.Value;
        var mean = sum / window.Count;

        if (window.Count < 2) return (mean, 0d);

        var variance = 0d;
        foreach (var reading in window)
        {
            var delta = reading.Value - mean;
            variance += delta * delta;
        }

        return (mean, Math.Sqrt(variance / (window.Count - 1)));
    }
}
