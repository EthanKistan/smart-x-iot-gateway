namespace SmartX.Core.Commands;

/// <summary>What an operator can tell a device, or a group of devices, to do.</summary>
public enum CommandAction
{
    /// <summary>Open a valve, or energise a pump or lighting relay.</summary>
    SwitchOn = 0,

    /// <summary>Close a valve, or cut a pump or lighting relay.</summary>
    SwitchOff = 1,

    Toggle = 2,

    /// <summary>Close every valve in the mesh at once — the "shut down all valves" action.</summary>
    ShutAllValves = 3,

    /// <summary>Cut every pump and lighting relay at once.</summary>
    StopAllPower = 4
}

/// <summary>One device's state before and after a command, which is what undo needs.</summary>
public sealed record CommandTarget(string MacAddress, string DisplayName, bool WasOn, bool IsOn);

/// <summary>
/// A manual override, as issued. It records the state of every device it touched before the
/// change, so reverting it restores exactly what was there — including a bulk command that
/// switched forty valves, some of which were already closed.
/// </summary>
public sealed record CommandRecord(
    string Id,
    CommandAction Action,
    string Description,
    IReadOnlyList<CommandTarget> Targets,
    string IssuedBy,
    DateTimeOffset IssuedAt);

/// <summary>
/// The history of manual override commands, held in a <see cref="Stack{T}"/>.
/// </summary>
/// <remarks>
/// Undo always reverts the most recent command first, which is exactly last-in-first-out, so a
/// stack is the structure that matches the operation: push on issue, pop on undo, both O(1),
/// and peek shows what undo would revert next. The depth is capped so a long-running gateway
/// does not hold every command ever sent; the oldest fall off the bottom.
/// </remarks>
public sealed class CommandHistory(int capacity = 200)
{
    private Stack<CommandRecord> _stack = new();
    private readonly Lock _gate = new();

    public int Count
    {
        get { lock (_gate) return _stack.Count; }
    }

    public void Push(CommandRecord record)
    {
        ArgumentNullException.ThrowIfNull(record);

        lock (_gate)
        {
            _stack.Push(record);

            if (_stack.Count > capacity)
            {
                // Rare, and Stack<T> cannot drop its bottom item, so rebuild without the oldest.
                // ToArray is newest-first; reversing it and skipping one replays oldest-to-newest.
                _stack = new Stack<CommandRecord>(_stack.ToArray().Reverse().Skip(1));
            }
        }
    }

    /// <summary>Removes and returns the most recent command, or false when there is nothing to undo.</summary>
    public bool TryPop(out CommandRecord record)
    {
        lock (_gate) return _stack.TryPop(out record!);
    }

    /// <summary>The command undo would revert next, without removing it.</summary>
    public bool TryPeek(out CommandRecord record)
    {
        lock (_gate) return _stack.TryPeek(out record!);
    }

    /// <summary>Newest first — the order the history panel shows, and the order undo walks.</summary>
    public IReadOnlyList<CommandRecord> Snapshot(int max)
    {
        lock (_gate) return _stack.Take(max).ToList();
    }
}
