using SmartX.Api.Data;
using SmartX.Core.Contracts;
using SmartX.Core.Models;

namespace SmartX.Api.Services;

/// <summary>
/// Builds the "while you were away" summary an operator sees when they start a shift.
/// </summary>
/// <remarks>
/// This is the return half of the engagement loop. The grid answers "what is wrong now";
/// this answers "what changed since I last looked" — which nodes misbehaved, whether the
/// fleet got better or worse, and what other operators raised or fixed. It gives a reason
/// to open the console at the start of every shift rather than only when an alarm goes off.
/// </remarks>
public sealed class ShiftSummaryService(
    OperatorLedger ledger, IssueTracker issues, SensorRegistry registry, GatewayStore store)
{
    public async Task<VisitSummaryDto> StartOrContinueShiftAsync(string operatorName, CancellationToken cancellationToken = default)
    {
        var fleetNow = registry.FleetScore();
        var visit = await ledger.VisitAsync(operatorName, fleetNow, cancellationToken);
        var record = visit.Operator;

        var anomalies = 0;
        var breaches = 0;
        var issuesOpened = 0;
        var issuesResolved = 0;
        IReadOnlyList<DeviceActivityDto> mostAffected = [];

        if (record.SummarySince is { } since)
        {
            var events = await store.EventsSinceAsync(since, cancellationToken);
            anomalies = events.Sum(e => e.Anomalies);
            breaches = events.Sum(e => e.Breaches);

            mostAffected = events
                .Where(e => registry.TryGet(e.MacAddress, out _))
                .OrderByDescending(e => e.Breaches)
                .ThenByDescending(e => e.Anomalies)
                .Take(5)
                .Select(e =>
                {
                    registry.TryGet(e.MacAddress, out var profile);
                    return new DeviceActivityDto(
                        profile.MacAddress, profile.DisplayName, e.Anomalies, e.Breaches, registry.ScoreFor(profile.MacAddress));
                })
                .ToList();

            issuesOpened = issues.OpenedSince(since);
            issuesResolved = issues.ResolvedSince(since);
        }

        var grid = registry.BuildPulseGrid();

        return new VisitSummaryDto(
            OperatorLedger.ToDto(record),
            visit.FirstVisit,
            visit.NewShift,
            visit.StreakExtended,
            visit.PointsAwarded,
            record.SummarySince,
            record.SummaryFleetScore,
            fleetNow,
            anomalies,
            breaches,
            mostAffected,
            issuesOpened,
            issuesResolved,
            issues.OpenCount(),
            issues.UnacknowledgedCount(),
            grid.Devices.Count(d => d.State != HealthState.Nominal));
    }
}
