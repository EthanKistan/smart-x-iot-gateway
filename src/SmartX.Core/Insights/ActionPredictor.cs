using SmartX.Core.Commands;

namespace SmartX.Core.Insights;

public enum ObservedActionKind
{
    Search = 0,
    Command = 1
}

/// <summary>Something an operator did: looked a device up, or sent it a command.</summary>
public sealed record ObservedAction(
    string Operator,
    ObservedActionKind Kind,
    string TargetMac,
    string TargetName,
    CommandAction? Command,
    string? Query,
    DateTimeOffset At);

/// <summary>A node that was alerting when an action was taken; the context the action is learnt against.</summary>
public readonly record struct AlertContext(string MacAddress, string DisplayName);

/// <summary>A recommended next action, with the evidence for it.</summary>
public sealed record Suggestion(
    string TriggerMac,
    string TriggerName,
    string TargetMac,
    string TargetName,
    CommandAction? Command,
    int Support,
    double Confidence,
    string Reason);

/// <summary>
/// Learns what operators do while particular nodes are alerting, and suggests it the next
/// time those nodes alert — before anyone has to search.
/// </summary>
/// <remarks>
/// <para>
/// Every search and command is recorded against the set of nodes that were alerting at that
/// moment. Over time this builds co-occurrence counts — "while Bed B Moisture was critical,
/// operators switched Pump A on 4 times" — held as a dictionary of dictionaries keyed by the
/// alerting node, so looking up what tends to follow one trigger is O(1).
/// </para>
/// <para>
/// A pattern becomes a suggestion only with enough evidence: it must have been seen at least
/// <see cref="MinSupport"/> times (support), and in at least <see cref="MinConfidence"/> of the
/// actions taken while that node was alerting (confidence). This is the support/confidence
/// test from association-rule mining, and it stops a single coincidence from being presented
/// as a habit.
/// </para>
/// <para>
/// Choosing the best k suggestions from every candidate uses a <see cref="PriorityQueue{TElement,TPriority}"/>
/// kept at size k as a min-heap: a candidate better than the weakest kept one replaces it.
/// That is O(n log k) rather than sorting every candidate.
/// </para>
/// </remarks>
public sealed class ActionPredictor
{
    public const int MinSupport = 2;
    public const double MinConfidence = 0.25;

    // trigger MAC -> action key -> times seen together.
    private readonly Dictionary<string, Dictionary<string, int>> _cooccurrence = new(StringComparer.OrdinalIgnoreCase);

    // trigger MAC -> number of actions taken while it was alerting (the confidence denominator).
    private readonly Dictionary<string, int> _actionsDuringTrigger = new(StringComparer.OrdinalIgnoreCase);

    private readonly Dictionary<string, (string Mac, string Name, CommandAction? Command)> _actions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _triggerNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _searchCounts = new(StringComparer.OrdinalIgnoreCase);

    // The most recent actions, oldest at the front: shown as the operator's query history.
    private readonly Queue<ObservedAction> _recent = new();
    private const int RecentCapacity = 50;

    private readonly Lock _gate = new();

    public long ActionsObserved { get; private set; }

    public void Record(ObservedAction action, IReadOnlyCollection<AlertContext> alerting)
    {
        ArgumentNullException.ThrowIfNull(action);
        ArgumentNullException.ThrowIfNull(alerting);

        var key = KeyFor(action);

        lock (_gate)
        {
            ActionsObserved++;
            _actions[key] = (action.TargetMac, action.TargetName, action.Command);

            if (action.Kind == ObservedActionKind.Search)
            {
                _searchCounts[action.TargetMac] = _searchCounts.GetValueOrDefault(action.TargetMac) + 1;
            }

            _recent.Enqueue(action);
            while (_recent.Count > RecentCapacity) _recent.Dequeue();

            foreach (var trigger in alerting)
            {
                // Looking up the very node that is alerting is what the grid already does for
                // the operator; learning it would only ever suggest the obvious.
                if (action.Kind == ObservedActionKind.Search &&
                    string.Equals(trigger.MacAddress, action.TargetMac, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                _triggerNames[trigger.MacAddress] = trigger.DisplayName;
                _actionsDuringTrigger[trigger.MacAddress] = _actionsDuringTrigger.GetValueOrDefault(trigger.MacAddress) + 1;

                if (!_cooccurrence.TryGetValue(trigger.MacAddress, out var counts))
                {
                    counts = new Dictionary<string, int>(StringComparer.Ordinal);
                    _cooccurrence[trigger.MacAddress] = counts;
                }

                counts[key] = counts.GetValueOrDefault(key) + 1;
            }
        }
    }

    /// <summary>The best <paramref name="take"/> suggestions for the nodes alerting right now.</summary>
    public IReadOnlyList<Suggestion> Suggest(IReadOnlyCollection<AlertContext> alertingNow, int take = 5)
    {
        ArgumentNullException.ThrowIfNull(alertingNow);
        if (take <= 0) return [];

        // Min-heap of the best `take` so far: the root is the weakest, and is the one replaced.
        var best = new PriorityQueue<Suggestion, double>();

        lock (_gate)
        {
            foreach (var trigger in alertingNow)
            {
                if (!_cooccurrence.TryGetValue(trigger.MacAddress, out var counts)) continue;
                var denominator = Math.Max(1, _actionsDuringTrigger.GetValueOrDefault(trigger.MacAddress));

                foreach (var (key, support) in counts)
                {
                    var confidence = (double)support / denominator;
                    if (support < MinSupport || confidence < MinConfidence) continue;

                    var (mac, name, command) = _actions[key];
                    var suggestion = new Suggestion(
                        trigger.MacAddress, trigger.DisplayName, mac, name, command, support,
                        Math.Round(confidence, 2), Explain(trigger.DisplayName, name, command, support, denominator));

                    // Confidence first, with more evidence breaking ties.
                    var score = confidence + Math.Log(1 + support) / 100d;

                    if (best.Count < take)
                    {
                        best.Enqueue(suggestion, score);
                    }
                    else if (best.TryPeek(out _, out var weakest) && score > weakest)
                    {
                        best.DequeueEnqueue(suggestion, score);
                    }
                }
            }
        }

        var result = new List<Suggestion>(best.Count);
        while (best.TryDequeue(out var suggestion, out _)) result.Add(suggestion);
        result.Reverse(); // Dequeued weakest first; the panel wants strongest first.

        // One suggestion per target and command, even if several alerting nodes point to it.
        return result
            .GroupBy(s => (s.TargetMac, s.Command))
            .Select(g => g.First())
            .ToList();
    }

    /// <summary>Most recent actions, newest first.</summary>
    public IReadOnlyList<ObservedAction> Recent(int max)
    {
        lock (_gate) return _recent.Reverse().Take(max).ToList();
    }

    /// <summary>Devices operators look up most, most first.</summary>
    public IReadOnlyList<(string MacAddress, int Searches)> MostSearched(int max)
    {
        lock (_gate)
        {
            return _searchCounts
                .OrderByDescending(kv => kv.Value)
                .Take(max)
                .Select(kv => (kv.Key, kv.Value))
                .ToList();
        }
    }

    private static string KeyFor(ObservedAction action) => action.Kind == ObservedActionKind.Search
        ? $"search|{action.TargetMac.ToUpperInvariant()}"
        : $"command|{action.TargetMac.ToUpperInvariant()}|{action.Command}";

    private static string Explain(string trigger, string target, CommandAction? command, int support, int outOf)
    {
        var what = command switch
        {
            null => $"looked up {target}",
            CommandAction.SwitchOn => $"switched {target} on",
            CommandAction.SwitchOff => $"switched {target} off",
            CommandAction.Toggle => $"toggled {target}",
            CommandAction.ShutAllValves => "shut all valves",
            CommandAction.StopAllPower => "stopped all pumps and relays",
            _ => $"acted on {target}"
        };

        return $"While {trigger} was alerting, operators {what} in {support} of {outOf} actions.";
    }
}
