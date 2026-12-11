using SmartX.Core.Models;

namespace SmartX.Core.Streaming;

public enum AlertKind
{
    Disconnected = 0,
    Reconnected = 1,
    Fault = 2,
    Recovered = 3
}

public sealed record StreamAlert(
    string Id,
    string MacAddress,
    string DisplayName,
    AlertKind Kind,
    HealthState State,
    string Message,
    DateTimeOffset At);

/// <summary>A node's condition at one moment, as the tracker sees it.</summary>
public readonly record struct NodeCondition(string MacAddress, string DisplayName, HealthState State, string Headline);

/// <summary>
/// Turns a stream of node conditions into alerts, raising each one once.
/// </summary>
/// <remarks>
/// <para>
/// The grid is re-evaluated every couple of seconds, and a node that has dropped off the mesh
/// is "offline" at every one of those evaluations. Without memory, each evaluation would raise
/// a fresh disconnect alert for the same outage. Two <see cref="HashSet{T}"/>s hold that
/// memory: the nodes currently disconnected, and the nodes currently in a fault state.
/// </para>
/// <para>
/// <see cref="HashSet{T}.Add"/> returns false for an element already present, in O(1), so
/// "is this new?" and "remember it" are one operation. An alert is raised only when the add
/// succeeds; every repeat is counted as suppressed instead. <see cref="HashSet{T}.Remove"/>
/// returning true is likewise the moment a node recovers.
/// </para>
/// </remarks>
public sealed class AlertTracker
{
    private readonly HashSet<string> _disconnected = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _faulted = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();

    /// <summary>Repeat observations of a condition already alerted on, which were not raised again.</summary>
    public long SuppressedDuplicates { get; private set; }

    public IReadOnlyList<StreamAlert> Update(IEnumerable<NodeCondition> conditions, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(conditions);
        var raised = new List<StreamAlert>();

        lock (_gate)
        {
            foreach (var node in conditions)
            {
                if (node.State == HealthState.Offline)
                {
                    if (_disconnected.Add(node.MacAddress))
                    {
                        raised.Add(Alert(node, AlertKind.Disconnected, node.Headline, now));
                    }
                    else
                    {
                        SuppressedDuplicates++;
                    }

                    // A silent node cannot also be reporting a fault; that fault has ended.
                    _faulted.Remove(node.MacAddress);
                    continue;
                }

                if (_disconnected.Remove(node.MacAddress))
                {
                    raised.Add(Alert(node, AlertKind.Reconnected, "Reporting again", now));
                }

                var isFault = node.State is HealthState.Anomalous or HealthState.Critical;

                if (isFault)
                {
                    if (_faulted.Add(node.MacAddress)) raised.Add(Alert(node, AlertKind.Fault, node.Headline, now));
                    else SuppressedDuplicates++;
                }
                else if (_faulted.Remove(node.MacAddress))
                {
                    raised.Add(Alert(node, AlertKind.Recovered, "Back within normal range", now));
                }
            }
        }

        return raised;
    }

    /// <summary>Forgets a deregistered node, so its outage does not linger in the sets.</summary>
    public void Forget(string macAddress)
    {
        lock (_gate)
        {
            _disconnected.Remove(macAddress);
            _faulted.Remove(macAddress);
        }
    }

    public IReadOnlyList<string> Disconnected()
    {
        lock (_gate) return _disconnected.ToList();
    }

    public IReadOnlyList<string> Faulted()
    {
        lock (_gate) return _faulted.ToList();
    }

    public bool IsAlerting(string macAddress)
    {
        lock (_gate) return _disconnected.Contains(macAddress) || _faulted.Contains(macAddress);
    }

    private static StreamAlert Alert(NodeCondition node, AlertKind kind, string message, DateTimeOffset at) =>
        new(Guid.NewGuid().ToString("N"), node.MacAddress, node.DisplayName, kind, node.State, message, at);
}
