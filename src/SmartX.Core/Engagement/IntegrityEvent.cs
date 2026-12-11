namespace SmartX.Core.Engagement;

/// <summary>
/// One anomaly the engine scored against a node. These are what the dashboard replays as
/// "what happened while you were away", so they are kept after the live state has moved on.
/// </summary>
public sealed record IntegrityEvent(
    string MacAddress,
    DateTimeOffset At,
    double Value,
    double ZScore,
    bool EnvelopeBreach,
    double ScoreAfter);

/// <summary>
/// The part of a node's scoring state worth keeping across a restart. Without it every
/// score, streak and tier would reset to Unrated whenever the gateway restarted, and an
/// operator coming back the next day would find the record they had been building wiped.
/// </summary>
public sealed record IntegrityStateSnapshot(
    string MacAddress,
    double Score,
    int CleanStreak,
    int BestStreak,
    int AnomalyCount,
    long TotalPackets,
    DateTimeOffset LastSeen);
