using SmartX.Core.Commands;
using SmartX.Core.Contracts;
using SmartX.Core.Insights;
using SmartX.Core.Models;

namespace SmartX.Api.Services;

/// <summary>
/// Manual override commands: switching valves, pumps and lighting relays, and undoing them.
/// </summary>
/// <remarks>
/// The commanded state of every switchable device lives in a <see cref="Dictionary{TKey,TValue}"/>
/// keyed by MAC address, so the simulator asking "is this pump on?" for every packet is an
/// O(1) lookup. Every command is pushed onto a <see cref="CommandHistory"/> stack with each
/// device's previous state, so undo pops the newest and puts exactly that back.
/// </remarks>
public sealed class CommandCenter(SensorRegistry registry, StreamHub hub, ILogger<CommandCenter> logger)
{
    private sealed record SwitchState(bool IsOn, DateTimeOffset? ChangedAt, string? ChangedBy);

    private readonly Dictionary<string, SwitchState> _states = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();

    public CommandHistory History { get; } = new();

    public static bool IsSwitchable(SensorProfile profile) =>
        profile.Category is SensorCategory.Actuator or SensorCategory.PowerConsumption;

    /// <summary>
    /// Whether a device is commanded on. Valves start shut; pumps and lighting start running,
    /// because that is how the simulated site is deployed before anyone intervenes.
    /// </summary>
    public bool IsOn(SensorProfile profile)
    {
        lock (_gate)
        {
            return _states.TryGetValue(profile.MacAddress, out var state)
                ? state.IsOn
                : profile.Category == SensorCategory.PowerConsumption;
        }
    }

    public IReadOnlyList<ActuatorDto> Actuators()
    {
        var switchable = registry.Profiles.Where(IsSwitchable).OrderBy(p => p.Category).ThenBy(p => p.DisplayName);

        lock (_gate)
        {
            return switchable.Select(p =>
            {
                _states.TryGetValue(p.MacAddress, out var state);
                var (on, off) = Labels(p);
                return new ActuatorDto(
                    p.MacAddress, p.DisplayName, p.Category, p.Location,
                    state?.IsOn ?? p.Category == SensorCategory.PowerConsumption,
                    on, off, state?.ChangedAt, state?.ChangedBy);
            }).ToList();
        }
    }

    public CommandResultDto Execute(CommandRequest request)
    {
        var who = request.OperatorName.Trim();
        var now = DateTimeOffset.UtcNow;
        List<SensorProfile> devices;
        string description;

        switch (request.Action)
        {
            case CommandAction.ShutAllValves:
                devices = registry.Profiles.Where(p => p.Category == SensorCategory.Actuator).ToList();
                description = "Shut all valves";
                break;

            case CommandAction.StopAllPower:
                devices = registry.Profiles.Where(p => p.Category == SensorCategory.PowerConsumption).ToList();
                description = "Stop all pumps and relays";
                break;

            default:
                if (string.IsNullOrWhiteSpace(request.MacAddress) || !registry.TryGet(request.MacAddress, out var single))
                {
                    throw new KeyNotFoundException($"MAC '{request.MacAddress}' is not registered.");
                }
                if (!IsSwitchable(single))
                {
                    throw new InvalidOperationException($"{single.DisplayName} is a {single.Category} sensor and has nothing to switch.");
                }
                devices = [single];
                description = "";
                break;
        }

        if (devices.Count == 0) throw new InvalidOperationException("There are no devices of that kind to switch.");

        var targets = new List<CommandTarget>(devices.Count);

        lock (_gate)
        {
            foreach (var device in devices)
            {
                var wasOn = _states.TryGetValue(device.MacAddress, out var current)
                    ? current.IsOn
                    : device.Category == SensorCategory.PowerConsumption;

                var isOn = request.Action switch
                {
                    CommandAction.SwitchOn => true,
                    CommandAction.SwitchOff or CommandAction.ShutAllValves or CommandAction.StopAllPower => false,
                    _ => !wasOn
                };

                _states[device.MacAddress] = new SwitchState(isOn, now, who);
                targets.Add(new CommandTarget(device.MacAddress, device.DisplayName, wasOn, isOn));
            }
        }

        // A deliberate change is not an anomaly: let each device establish its new normal.
        foreach (var target in targets.Where(t => t.WasOn != t.IsOn)) registry.Rebaseline(target.MacAddress);

        if (description.Length == 0)
        {
            var (on, off) = Labels(devices[0]);
            description = $"{(targets[0].IsOn ? on : off)} {devices[0].DisplayName}";
        }

        var record = new CommandRecord(Guid.NewGuid().ToString("N"), request.Action, description, targets, who, now);
        History.Push(record);

        var single0 = devices.Count == 1 ? devices[0] : null;
        hub.Predictor.Record(
            new ObservedAction(who, ObservedActionKind.Command,
                single0?.MacAddress ?? "*", single0?.DisplayName ?? description, request.Action, null, now),
            hub.AlertingNow().ToList());

        logger.LogInformation("{Operator}: {Command} ({Count} devices).", who, description, targets.Count);

        var changed = targets.Count(t => t.WasOn != t.IsOn);
        return new CommandResultDto(record,
            changed == targets.Count ? $"{description}." : $"{description}: {changed} of {targets.Count} changed, the rest were already there.",
            History.Count);
    }

    /// <summary>Reverts the most recent command, or returns null when there is nothing to undo.</summary>
    public CommandResultDto? Undo(string operatorName)
    {
        if (!History.TryPop(out var record)) return null;

        var now = DateTimeOffset.UtcNow;
        var who = operatorName.Trim();

        lock (_gate)
        {
            foreach (var target in record.Targets)
            {
                _states[target.MacAddress] = new SwitchState(target.WasOn, now, who);
            }
        }

        foreach (var target in record.Targets.Where(t => t.WasOn != t.IsOn)) registry.Rebaseline(target.MacAddress);

        logger.LogInformation("{Operator} undid: {Command}.", who, record.Description);
        return new CommandResultDto(record, $"Undid \"{record.Description}\".", History.Count);
    }

    public void Forget(string macAddress)
    {
        lock (_gate) _states.Remove(macAddress);
    }

    private static (string On, string Off) Labels(SensorProfile profile) =>
        profile.Category == SensorCategory.Actuator ? ("Open", "Shut") : ("Start", "Stop");
}
