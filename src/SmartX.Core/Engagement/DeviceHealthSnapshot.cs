using SmartX.Core.Models;

namespace SmartX.Core.Engagement;

/// <summary>Gamified reliability tier derived from the signal integrity score.</summary>
public enum IntegrityTier
{
    Unrated = 0,
    Bronze = 1,
    Silver = 2,
    Gold = 3,
    Platinum = 4
}

/// <summary>
/// One tile in the Signal Integrity Pulse Grid. Everything the tile needs to render is
/// computed server-side so the browser only paints.
/// </summary>
public sealed class DeviceHealthSnapshot
{
    public required string MacAddress { get; init; }
    public required string DisplayName { get; init; }
    public required string Location { get; init; }
    public required SensorCategory Category { get; init; }
    public required string Unit { get; init; }
    public required string Metric { get; init; }

    public double LatestValue { get; init; }
    public double RollingMean { get; init; }
    public double RollingStdDev { get; init; }

    /// <summary>Standard scores away from the rolling mean; the anomaly signal.</summary>
    public double ZScore { get; init; }

    public HealthState State { get; init; }

    /// <summary>0 = calm, 1 = maximum urgency. Drives both hue and pulse rate on the tile.</summary>
    public double Severity { get; init; }

    /// <summary>Animation period in milliseconds, pre-computed from <see cref="Severity"/>.</summary>
    public int PulsePeriodMs { get; init; }

    public double SignalIntegrityScore { get; init; }
    public IntegrityTier Tier { get; init; }

    /// <summary>Consecutive in-envelope readings. Resets to zero on any anomaly.</summary>
    public int CleanStreak { get; init; }
    public int BestStreak { get; init; }

    public long TotalPackets { get; init; }
    public int AnomalyCount { get; init; }
    public DateTimeOffset LastSeen { get; init; }
    public double SecondsSinceLastSeen { get; init; }

    /// <summary>
    /// Seconds since the anomaly the tile is still showing, when the state on screen is a held
    /// alert rather than the latest reading; null when the tile shows the live state.
    /// </summary>
    public double? AlertAgeSeconds { get; init; }

    /// <summary>Oldest-first recent values, rendered as an inline SVG sparkline.</summary>
    public double[] Sparkline { get; init; } = [];

    /// <summary>Short plain-language reason shown under the tile, e.g. "4.1σ above normal".</summary>
    public string Headline { get; init; } = "";

    /// <summary>
    /// Where the recursive tree walk found this node, root to leaf. Settable rather than
    /// init because the scoring engine builds the snapshot and knows nothing about
    /// topology; the registry fills these in afterwards from one walk over the whole tree.
    /// </summary>
    public string? DeploymentPath { get; set; }

    /// <summary>Tiers between the gateway root and this node, inclusive of both.</summary>
    public int DeploymentDepth { get; set; }
}
