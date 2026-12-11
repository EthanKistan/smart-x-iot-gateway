using SmartX.Api.Data;
using SmartX.Core.Contracts;
using SmartX.Core.Engagement;

namespace SmartX.Api.Services;

public enum OperatorAction
{
    Report,
    Acknowledge,
    Resolve
}

/// <summary>What happened when an operator opened the console.</summary>
public sealed record VisitOutcome(
    OperatorRecord Operator,
    bool FirstVisit,
    bool NewShift,
    bool StreakExtended,
    int PointsAwarded);

/// <summary>
/// The people using the console: their visit streaks, points and what they have done about
/// the issues raised. Held in memory for lookups and written through to SQLite on every change.
/// </summary>
/// <remarks>
/// Writers are serialised with a <see cref="SemaphoreSlim"/> rather than a lock because each
/// change awaits its database write, and a lock cannot be held across an await.
/// </remarks>
public sealed class OperatorLedger(GatewayStore store, ILogger<OperatorLedger> logger)
{
    private readonly Dictionary<string, OperatorRecord> _operators = new(StringComparer.OrdinalIgnoreCase);
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    public async Task RestoreAsync(CancellationToken cancellationToken = default)
    {
        var records = await store.LoadOperatorsAsync(cancellationToken);
        lock (_operators)
        {
            foreach (var record in records) _operators[record.Name] = record;
        }
        logger.LogInformation("Restored {Count} operator records.", records.Count);
    }

    public bool TryGet(string name, out OperatorRecord record)
    {
        lock (_operators) return _operators.TryGetValue(name.Trim(), out record!);
    }

    /// <summary>
    /// Records an operator opening the console. A visit more than
    /// <see cref="OperatorProgress.SessionGap"/> after their last activity starts a new shift:
    /// the summary window moves to cover the time they were away, and the first shift of a
    /// calendar day extends their streak and earns the daily points.
    /// </summary>
    public async Task<VisitOutcome> VisitAsync(string name, double fleetScore, CancellationToken cancellationToken = default)
    {
        var trimmed = name.Trim();
        var now = DateTimeOffset.UtcNow;
        var today = DateOnly.FromDateTime(now.LocalDateTime);

        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            OperatorRecord? existing;
            lock (_operators) _operators.TryGetValue(trimmed, out existing);

            var record = existing is null ? new OperatorRecord { Name = trimmed, FirstSeen = now } : Copy(existing);
            var firstVisit = existing is null;
            var newShift = firstVisit || now - record.LastVisit > OperatorProgress.SessionGap;
            var streakExtended = false;
            var points = 0;

            if (newShift)
            {
                DateOnly? lastDay = firstVisit ? null : DateOnly.FromDateTime(record.LastVisit.LocalDateTime);
                var streak = OperatorProgress.NextVisitStreak(lastDay, today, record.VisitStreak);

                // Daily points only for the first shift of a day, so reopening the tab is not farming.
                if (lastDay != today)
                {
                    points = OperatorProgress.PointsForDailyVisit;
                    streakExtended = !firstVisit && streak > record.VisitStreak;
                }

                record.SummarySince = firstVisit ? null : record.LastVisit;
                record.SummaryFleetScore = firstVisit ? null : record.LastFleetScore;
                record.VisitCount++;
                record.VisitStreak = streak;
                record.BestVisitStreak = Math.Max(record.BestVisitStreak, streak);
                record.Points += points;
            }

            record.LastVisit = now;
            record.LastFleetScore = fleetScore;

            await store.SaveOperatorAsync(record, cancellationToken);
            lock (_operators) _operators[record.Name] = record;

            return new VisitOutcome(Copy(record), firstVisit, newShift, streakExtended, points);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <summary>Credits an operator for acting on an issue, and returns the points it earned.</summary>
    public async Task<(OperatorRecord Operator, int Points)> AwardAsync(
        string name, OperatorAction action, CancellationToken cancellationToken = default)
    {
        var trimmed = name.Trim();

        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            OperatorRecord? existing;
            lock (_operators) _operators.TryGetValue(trimmed, out existing);

            var now = DateTimeOffset.UtcNow;
            var record = existing is null
                ? new OperatorRecord { Name = trimmed, FirstSeen = now, LastVisit = now, VisitCount = 1, VisitStreak = 1, BestVisitStreak = 1 }
                : Copy(existing);

            var points = action switch
            {
                OperatorAction.Report => OperatorProgress.PointsForReport,
                OperatorAction.Acknowledge => OperatorProgress.PointsForAcknowledge,
                OperatorAction.Resolve => OperatorProgress.PointsForResolve,
                _ => 0
            };

            switch (action)
            {
                case OperatorAction.Report: record.IssuesReported++; break;
                case OperatorAction.Acknowledge: record.IssuesAcknowledged++; break;
                case OperatorAction.Resolve: record.IssuesResolved++; break;
            }

            record.Points += points;
            record.LastVisit = now;

            await store.SaveOperatorAsync(record, cancellationToken);
            lock (_operators) _operators[record.Name] = record;

            return (Copy(record), points);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public IReadOnlyList<LeaderboardEntryDto> Leaderboard(int take)
    {
        lock (_operators)
        {
            return _operators.Values
                .OrderByDescending(o => o.Points)
                .ThenByDescending(o => o.IssuesResolved)
                .ThenBy(o => o.Name, StringComparer.OrdinalIgnoreCase)
                .Take(take)
                .Select(o => new LeaderboardEntryDto(
                    o.Name, o.Points, OperatorProgress.RankFor(o.Points), o.VisitStreak, o.IssuesResolved))
                .ToList();
        }
    }

    public static OperatorProfileDto ToDto(OperatorRecord record)
    {
        var next = OperatorProgress.NextRank(record.Points);

        return new OperatorProfileDto(
            record.Name,
            record.FirstSeen,
            record.LastVisit,
            record.VisitCount,
            record.VisitStreak,
            record.BestVisitStreak,
            record.Points,
            OperatorProgress.RankFor(record.Points),
            next?.Title,
            next?.PointsNeeded ?? 0,
            next?.Threshold ?? record.Points,
            record.IssuesReported,
            record.IssuesAcknowledged,
            record.IssuesResolved);
    }

    // Records are copied on the way in and out, so a failed save never leaves a half-applied
    // change in the dictionary and callers never mutate the stored instance.
    private static OperatorRecord Copy(OperatorRecord source) => new()
    {
        Name = source.Name,
        FirstSeen = source.FirstSeen,
        LastVisit = source.LastVisit,
        SummarySince = source.SummarySince,
        SummaryFleetScore = source.SummaryFleetScore,
        LastFleetScore = source.LastFleetScore,
        VisitCount = source.VisitCount,
        VisitStreak = source.VisitStreak,
        BestVisitStreak = source.BestVisitStreak,
        Points = source.Points,
        IssuesReported = source.IssuesReported,
        IssuesAcknowledged = source.IssuesAcknowledged,
        IssuesResolved = source.IssuesResolved
    };
}
