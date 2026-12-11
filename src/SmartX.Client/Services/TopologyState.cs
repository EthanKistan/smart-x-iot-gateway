namespace SmartX.Client.Services;

/// <summary>
/// What the operator had set up on the Network Topology page: the nodes they are simulating as
/// failed, the node they selected, and the history window they were reading. It lives for the
/// browser session, so a "what if Relay North dies" scenario survives a trip to another page.
/// </summary>
/// <remarks>
/// The failures are only ever sent as a query string, so they change nothing on the gateway and
/// nothing for any other operator.
/// </remarks>
public sealed class TopologyState
{
    private readonly HashSet<string> _failed = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyCollection<string> Failed => _failed;

    public string? SelectedMac { get; set; }

    /// <summary>Draw the backbone (MST) route on the map rather than the fewest-hops one.</summary>
    public bool ShowBackboneRoute { get; set; }

    /// <summary>History window in operator time (UTC+2); null until the page sets a default.</summary>
    public DateTime? HistoryFrom { get; set; }
    public DateTime? HistoryTo { get; set; }
    public int HistoryPage { get; set; }

    public bool IsFailed(string mac) => _failed.Contains(mac);

    public void ToggleFailed(string mac)
    {
        if (!_failed.Remove(mac)) _failed.Add(mac);
    }

    public void ClearFailures() => _failed.Clear();

    /// <summary>"?failed=A,B" for the topology endpoints, or "" when nothing is failed.</summary>
    public string FailedQuery(char lead = '?') =>
        _failed.Count == 0 ? "" : $"{lead}failed={Uri.EscapeDataString(string.Join(',', _failed.Order()))}";
}
