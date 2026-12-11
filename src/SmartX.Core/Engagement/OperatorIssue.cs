namespace SmartX.Core.Engagement;

public enum IssueSeverity
{
    Low = 0,
    Medium = 1,
    High = 2,
    Critical = 3
}

/// <summary>Open → Acknowledged → Resolved. An issue only ever moves forward.</summary>
public enum IssueStatus
{
    Open = 0,
    Acknowledged = 1,
    Resolved = 2
}

/// <summary>
/// A problem an operator has reported against a node — a loose probe, a reading that looks
/// wrong, a relay that keeps dropping. The grid shows what the telemetry says; these record
/// what the people watching it noticed, and who has taken ownership of each one.
/// </summary>
public sealed class OperatorIssue
{
    public required string Id { get; init; }
    public required string MacAddress { get; init; }
    public required string Title { get; init; }
    public string? Details { get; init; }
    public IssueSeverity Severity { get; init; }

    public IssueStatus Status { get; private set; } = IssueStatus.Open;

    public required string ReportedBy { get; init; }
    public DateTimeOffset ReportedAt { get; init; }

    public string? AcknowledgedBy { get; private set; }
    public DateTimeOffset? AcknowledgedAt { get; private set; }

    public string? ResolvedBy { get; private set; }
    public DateTimeOffset? ResolvedAt { get; private set; }
    public string? Resolution { get; private set; }

    public bool IsOpen => Status != IssueStatus.Resolved;

    public void Acknowledge(string operatorName, DateTimeOffset at)
    {
        if (Status != IssueStatus.Open)
        {
            throw new InvalidOperationException($"Issue is already {Status.ToString().ToLowerInvariant()}.");
        }

        Status = IssueStatus.Acknowledged;
        AcknowledgedBy = operatorName;
        AcknowledgedAt = at;
    }

    public void Resolve(string operatorName, string? resolution, DateTimeOffset at)
    {
        if (Status == IssueStatus.Resolved)
        {
            throw new InvalidOperationException("Issue is already resolved.");
        }

        // Resolving straight from Open is allowed; it counts as acknowledging it too.
        AcknowledgedBy ??= operatorName;
        AcknowledgedAt ??= at;

        Status = IssueStatus.Resolved;
        ResolvedBy = operatorName;
        ResolvedAt = at;
        Resolution = string.IsNullOrWhiteSpace(resolution) ? null : resolution.Trim();
    }

    /// <summary>Rebuilds an issue read back from storage, in whatever state it was saved.</summary>
    public static OperatorIssue Rehydrate(
        string id, string macAddress, string title, string? details, IssueSeverity severity,
        IssueStatus status, string reportedBy, DateTimeOffset reportedAt,
        string? acknowledgedBy, DateTimeOffset? acknowledgedAt,
        string? resolvedBy, DateTimeOffset? resolvedAt, string? resolution) => new()
    {
        Id = id,
        MacAddress = macAddress,
        Title = title,
        Details = details,
        Severity = severity,
        ReportedBy = reportedBy,
        ReportedAt = reportedAt,
        Status = status,
        AcknowledgedBy = acknowledgedBy,
        AcknowledgedAt = acknowledgedAt,
        ResolvedBy = resolvedBy,
        ResolvedAt = resolvedAt,
        Resolution = resolution
    };
}
