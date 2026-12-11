using SmartX.Api.Data;
using SmartX.Core.Contracts;
using SmartX.Core.Engagement;

namespace SmartX.Api.Services;

public sealed class IssueNotFoundException(string id) : Exception($"No issue with id '{id}'.");

/// <summary>
/// Issues raised by operators against nodes, kept in a <see cref="List{T}"/>.
/// </summary>
/// <remarks>
/// <para>
/// A list fits because the board is read far more than it is written and always as a whole:
/// filtered by status, sorted by severity, counted for the dashboard. Insertion order is
/// report order, which is what "since your last shift" counts against, and the volume is a
/// handful of issues a day, so a linear scan for one id costs nothing worth indexing away.
/// </para>
/// <para>
/// Every change is written to SQLite before it is applied here. A change is made on a copy,
/// saved, and only then swapped into the list, so a failed write leaves the board as it was
/// instead of showing a state the database does not have.
/// </para>
/// </remarks>
public sealed class IssueTracker(
    GatewayStore store, OperatorLedger ledger, SensorRegistry registry, ILogger<IssueTracker> logger)
{
    private readonly List<OperatorIssue> _issues = [];
    private readonly SemaphoreSlim _writeGate = new(1, 1);

    public async Task RestoreAsync(CancellationToken cancellationToken = default)
    {
        var records = await store.LoadIssuesAsync(cancellationToken);

        lock (_issues)
        {
            _issues.Clear();
            _issues.AddRange(records
                .OrderBy(r => r.ReportedAt)
                .Select(r => OperatorIssue.Rehydrate(
                    r.Id, r.MacAddress, r.Title, r.Details, (IssueSeverity)r.Severity, (IssueStatus)r.Status,
                    r.ReportedBy, r.ReportedAt, r.AcknowledgedBy, r.AcknowledgedAt,
                    r.ResolvedBy, r.ResolvedAt, r.Resolution)));
        }

        logger.LogInformation("Restored {Count} operator issues.", records.Count);
    }

    /// <summary>The board: open work first, worst first, newest first within that.</summary>
    public IReadOnlyList<IssueDto> List(IssueStatus? status = null, string? macAddress = null)
    {
        var mac = macAddress is null ? null : SensorRegistry.Normalise(macAddress);

        lock (_issues)
        {
            return _issues
                .Where(i => status is null || i.Status == status)
                .Where(i => mac is null || string.Equals(i.MacAddress, mac, StringComparison.OrdinalIgnoreCase))
                .OrderBy(i => i.Status)
                .ThenByDescending(i => i.Severity)
                .ThenByDescending(i => i.ReportedAt)
                .Select(ToDto)
                .ToList();
        }
    }

    public int OpenCount()
    {
        lock (_issues) return _issues.Count(i => i.IsOpen);
    }

    public int UnacknowledgedCount()
    {
        lock (_issues) return _issues.Count(i => i.Status == IssueStatus.Open);
    }

    public int OpenedSince(DateTimeOffset since)
    {
        lock (_issues) return _issues.Count(i => i.ReportedAt > since);
    }

    public int ResolvedSince(DateTimeOffset since)
    {
        lock (_issues) return _issues.Count(i => i.ResolvedAt > since);
    }

    public async Task<IssueActionResultDto> ReportAsync(ReportIssueRequest request, CancellationToken cancellationToken = default)
    {
        if (!registry.TryGet(request.MacAddress, out var profile))
        {
            throw new InvalidOperationException($"MAC '{request.MacAddress}' is not registered.");
        }

        var issue = new OperatorIssue
        {
            Id = Guid.NewGuid().ToString("N"),
            MacAddress = profile.MacAddress,
            Title = request.Title.Trim(),
            Details = string.IsNullOrWhiteSpace(request.Details) ? null : request.Details.Trim(),
            Severity = request.Severity,
            ReportedBy = request.ReportedBy.Trim(),
            ReportedAt = DateTimeOffset.UtcNow
        };

        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            await store.SaveIssueAsync(issue, cancellationToken);
            lock (_issues) _issues.Add(issue);
        }
        finally
        {
            _writeGate.Release();
        }

        var (operatorRecord, points) = await ledger.AwardAsync(issue.ReportedBy, OperatorAction.Report, cancellationToken);
        return new IssueActionResultDto(ToDto(issue), points, OperatorLedger.ToDto(operatorRecord));
    }

    public Task<IssueActionResultDto> AcknowledgeAsync(string id, string operatorName, CancellationToken cancellationToken = default) =>
        ApplyAsync(id, operatorName, OperatorAction.Acknowledge,
            (issue, now) => issue.Acknowledge(operatorName.Trim(), now), cancellationToken);

    public Task<IssueActionResultDto> ResolveAsync(
        string id, string operatorName, string? resolution, CancellationToken cancellationToken = default) =>
        ApplyAsync(id, operatorName, OperatorAction.Resolve,
            (issue, now) => issue.Resolve(operatorName.Trim(), resolution, now), cancellationToken);

    /// <summary>Drops a deregistered node's issues; the database cascade has already removed the rows.</summary>
    public int ForgetDevice(string macAddress)
    {
        lock (_issues)
        {
            return _issues.RemoveAll(i => string.Equals(i.MacAddress, macAddress, StringComparison.OrdinalIgnoreCase));
        }
    }

    private async Task<IssueActionResultDto> ApplyAsync(
        string id, string operatorName, OperatorAction action,
        Action<OperatorIssue, DateTimeOffset> transition, CancellationToken cancellationToken)
    {
        OperatorIssue updated;

        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            OperatorIssue? current;
            lock (_issues) current = _issues.Find(i => i.Id == id);
            if (current is null) throw new IssueNotFoundException(id);

            // Throws InvalidOperationException for a move the workflow does not allow.
            updated = Copy(current);
            transition(updated, DateTimeOffset.UtcNow);

            await store.SaveIssueAsync(updated, cancellationToken);

            // Looked up again rather than reusing an index: a deregistration may have removed
            // other issues from the list while the write was in flight.
            lock (_issues)
            {
                var index = _issues.FindIndex(i => i.Id == id);
                if (index >= 0) _issues[index] = updated;
            }
        }
        finally
        {
            _writeGate.Release();
        }

        var (operatorRecord, points) = await ledger.AwardAsync(operatorName, action, cancellationToken);
        return new IssueActionResultDto(ToDto(updated), points, OperatorLedger.ToDto(operatorRecord));
    }

    private IssueDto ToDto(OperatorIssue issue) => new(
        issue.Id,
        issue.MacAddress,
        registry.TryGet(issue.MacAddress, out var profile) ? profile.DisplayName : issue.MacAddress,
        issue.Title,
        issue.Details,
        issue.Severity,
        issue.Status,
        issue.ReportedBy,
        issue.ReportedAt,
        issue.AcknowledgedBy,
        issue.AcknowledgedAt,
        issue.ResolvedBy,
        issue.ResolvedAt,
        issue.Resolution);

    private static OperatorIssue Copy(OperatorIssue issue) => OperatorIssue.Rehydrate(
        issue.Id, issue.MacAddress, issue.Title, issue.Details, issue.Severity, issue.Status,
        issue.ReportedBy, issue.ReportedAt, issue.AcknowledgedBy, issue.AcknowledgedAt,
        issue.ResolvedBy, issue.ResolvedAt, issue.Resolution);
}
