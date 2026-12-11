using System.ComponentModel.DataAnnotations;
using SmartX.Core.Engagement;

namespace SmartX.Core.Contracts;

internal static class OperatorNameRule
{
    public const string Pattern = @"^[\p{L}\p{N}][\p{L}\p{N} .'\-]{1,39}$";
    public const string Message = "Use 2 to 40 letters, numbers, spaces, dots, hyphens or apostrophes.";
}

/// <summary>Sent when an operator opens the console, to start or continue their shift.</summary>
public sealed class OperatorVisitRequest
{
    [Required, RegularExpression(OperatorNameRule.Pattern, ErrorMessage = OperatorNameRule.Message)]
    public string Name { get; set; } = "";
}

public sealed class ReportIssueRequest
{
    [Required, RegularExpression(OperatorNameRule.Pattern, ErrorMessage = OperatorNameRule.Message)]
    public string ReportedBy { get; set; } = "";

    [Required]
    [RegularExpression(
        "^([0-9A-Fa-f]{2}[:-]){5}([0-9A-Fa-f]{2})$",
        ErrorMessage = "Pick the node the issue is about.")]
    public string MacAddress { get; set; } = "";

    [Required, StringLength(80, MinimumLength = 4)]
    public string Title { get; set; } = "";

    [StringLength(600)]
    public string? Details { get; set; }

    public IssueSeverity Severity { get; set; } = IssueSeverity.Medium;
}

public sealed class IssueActionRequest
{
    [Required, RegularExpression(OperatorNameRule.Pattern, ErrorMessage = OperatorNameRule.Message)]
    public string OperatorName { get; set; } = "";

    /// <summary>What fixed it. Only used when resolving.</summary>
    [StringLength(300)]
    public string? Resolution { get; set; }
}

public sealed record IssueDto(
    string Id,
    string MacAddress,
    string DeviceName,
    string Title,
    string? Details,
    IssueSeverity Severity,
    IssueStatus Status,
    string ReportedBy,
    DateTimeOffset ReportedAt,
    string? AcknowledgedBy,
    DateTimeOffset? AcknowledgedAt,
    string? ResolvedBy,
    DateTimeOffset? ResolvedAt,
    string? Resolution);

/// <summary>What an issue action earned, so the client can say so straight away.</summary>
public sealed record IssueActionResultDto(IssueDto Issue, int PointsAwarded, OperatorProfileDto Operator);

public sealed record OperatorProfileDto(
    string Name,
    DateTimeOffset FirstSeen,
    DateTimeOffset LastVisit,
    int VisitCount,
    int VisitStreak,
    int BestVisitStreak,
    int Points,
    string Rank,
    string? NextRank,
    int PointsToNextRank,
    int NextRankThreshold,
    int IssuesReported,
    int IssuesAcknowledged,
    int IssuesResolved);

public sealed record DeviceActivityDto(
    string MacAddress,
    string DisplayName,
    int Anomalies,
    int Breaches,
    double? CurrentScore);

/// <summary>
/// "While you were away." Built when an operator starts a new shift, from what the gateway
/// recorded between their previous shift and now.
/// </summary>
public sealed record VisitSummaryDto(
    OperatorProfileDto Operator,
    bool FirstVisit,
    bool NewShift,
    bool StreakExtended,
    int PointsAwarded,
    DateTimeOffset? Since,
    double? FleetScoreThen,
    double FleetScoreNow,
    int AnomaliesSince,
    int BreachesSince,
    IReadOnlyList<DeviceActivityDto> MostAffected,
    int IssuesOpenedSince,
    int IssuesResolvedSince,
    int OpenIssues,
    int UnacknowledgedIssues,
    int DevicesNeedingAttention);

public sealed record LeaderboardEntryDto(
    string Name,
    int Points,
    string Rank,
    int VisitStreak,
    int IssuesResolved);
