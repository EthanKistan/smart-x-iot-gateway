using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using SmartX.Core.Contracts;
using SmartX.Core.Models;

namespace SmartX.Api.Services;

/// <summary>
/// Seeds a mesh and then drives it with mock telemetry. Three fault modes are injected —
/// slow drift, sharp spikes and total silence — so every state the grid can show actually
/// turns up during a demo instead of having to be staged by hand.
/// </summary>
/// <remarks>
/// The simulated devices behave like real ones: every reading is an HTTP POST to
/// <c>/api/telemetry/ingest</c>, so it goes through validation, the FIFO and priority queues
/// and the scorer exactly as an ESP32's would. Switchable devices report what the command
/// centre has set them to — a pump that has been stopped reports no draw.
/// </remarks>
public sealed class TelemetrySimulator : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(1200);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly SensorRegistry _registry;
    private readonly CommandCenter _commands;
    private readonly IServer _server;
    private readonly IHostApplicationLifetime _lifetime;
    private readonly ILogger<TelemetrySimulator> _logger;
    private readonly Random _random = new(7312);
    private readonly Dictionary<string, DeviceBehaviour> _behaviours = new(StringComparer.OrdinalIgnoreCase);
    private readonly bool _injectFaults;
    private HttpClient? _http;

    public TelemetrySimulator(
        SensorRegistry registry, CommandCenter commands, IServer server,
        IHostApplicationLifetime lifetime, IConfiguration configuration, ILogger<TelemetrySimulator> logger)
    {
        _registry = registry;
        _commands = commands;
        _server = server;
        _lifetime = lifetime;
        _logger = logger;

        // On by default. Turned off for a scripted demo, where a node dropping out at random
        // would contradict what is being shown; failures are then only the ones an operator makes.
        _injectFaults = configuration.GetValue("Simulator:InjectFaults", true);
    }

    private sealed class DeviceBehaviour
    {
        public double Baseline { get; init; }
        public double Noise { get; init; }
        public PayloadKind Kind { get; init; }
        public double Drift { get; set; }
        public int SilentTicksRemaining { get; set; }
    }

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        await SeedFleetAsync(cancellationToken);
        await base.StartAsync(cancellationToken);
    }

    private async Task SeedFleetAsync(CancellationToken cancellationToken)
    {
        var seeds = new (string Mac, string Name, string Location, SensorCategory Category,
            string Metric, string Unit, double Min, double Max, double Baseline, double Noise, PayloadKind Kind)[]
        {
            ("A4:CF:12:0B:11:01", "Bed A Moisture",   "Facility A / Zone 1 / Sub-Zone B", SensorCategory.Environmental,   "soil_moisture", "%",    35, 65, 48,   2.2, PayloadKind.Float),
            ("A4:CF:12:0B:11:02", "Bed B Moisture",   "Facility A / Zone 1 / Sub-Zone B", SensorCategory.Environmental,   "soil_moisture", "%",    35, 65, 51,   2.6, PayloadKind.Float),
            ("A4:CF:12:0B:11:03", "Canopy Temp",      "Facility A / Zone 1 / Sub-Zone A", SensorCategory.Environmental,   "air_temp",      "degC", 16, 29, 22.5, 0.9, PayloadKind.Float),
            ("A4:CF:12:0B:11:04", "Reservoir pH",     "Facility A / Zone 1 / Sub-Zone A", SensorCategory.Environmental,   "ph",            "pH",    5.4, 6.6, 6.0, 0.12, PayloadKind.Float),
            ("A4:CF:12:0B:22:01", "Pump A Draw",      "Facility A / Zone 2 / Pump Room",  SensorCategory.PowerConsumption,"power_draw",    "W",     0, 1400, 820,  55, PayloadKind.Integer),
            ("A4:CF:12:0B:22:02", "Pump B Draw",      "Facility A / Zone 2 / Pump Room",  SensorCategory.PowerConsumption,"power_draw",    "W",     0, 1400, 760,  60, PayloadKind.Integer),
            ("A4:CF:12:0B:22:03", "Lighting Rig",     "Facility A / Zone 2 / Canopy",     SensorCategory.PowerConsumption,"power_draw",    "W",     0, 2600, 1950, 90, PayloadKind.Integer),
            ("A4:CF:12:0B:33:01", "Valve 1",          "Facility A / Zone 1 / Sub-Zone B", SensorCategory.Actuator,        "valve_open",    "state", 0, 1, 0, 0, PayloadKind.Boolean),
            ("A4:CF:12:0B:33:02", "Valve 2",          "Facility A / Zone 1 / Sub-Zone A", SensorCategory.Actuator,        "valve_open",    "state", 0, 1, 0, 0, PayloadKind.Boolean),
            ("A4:CF:12:0B:44:01", "Gantry Strain",    "Facility B / Zone 4 / Gantry",     SensorCategory.StructuralIntegrity, "strain",    "ue",    0, 420, 180, 22, PayloadKind.Float),
            ("A4:CF:12:0B:55:01", "Relay North",      "Facility B / Zone 4 / Mast",       SensorCategory.NetworkRelay,    "rssi",          "dBm",  -85, -45, -62, 3.5, PayloadKind.Integer),
            ("A4:CF:12:0B:55:02", "Relay South",      "Facility B / Zone 5 / Mast",       SensorCategory.NetworkRelay,    "rssi",          "dBm",  -85, -45, -68, 4.0, PayloadKind.Integer)
        };

        var registered = 0;

        // The fleet is seeded once, into an empty gateway. After that the registry is the
        // operator's: a seeded node they deregister stays deregistered across restarts instead
        // of being quietly put back, and a restart reloads the rest from SQLite unchanged.
        var firstRun = _registry.Profiles.Count == 0;

        foreach (var seed in seeds)
        {
            if (firstRun)
            {
                await _registry.RegisterAsync(new SensorRegistrationRequest
                {
                    MacAddress = seed.Mac,
                    DisplayName = seed.Name,
                    Location = seed.Location,
                    Category = seed.Category,
                    Metric = seed.Metric,
                    Unit = seed.Unit,
                    ExpectedMin = seed.Min,
                    ExpectedMax = seed.Max,
                    Notes = "Seeded by the Smart-X mesh simulator."
                }, cancellationToken);
                registered++;
            }

            // The behaviour map is rebuilt either way, or a reloaded node would sit silent.
            _behaviours[SensorRegistry.Normalise(seed.Mac)] = new DeviceBehaviour
            {
                Baseline = seed.Baseline,
                Noise = seed.Noise,
                Kind = seed.Kind
            };
        }

        _logger.LogInformation(
            "Simulator ready: {New} nodes seeded, {Existing} already registered.",
            registered, _registry.Profiles.Count - registered);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // The server's address is only known once it is listening.
        var started = new TaskCompletionSource();
        using (_lifetime.ApplicationStarted.Register(() => started.TrySetResult()))
        {
            await started.Task.WaitAsync(stoppingToken);
        }

        _http = new HttpClient { BaseAddress = OwnAddress(), Timeout = TimeSpan.FromSeconds(10) };
        _logger.LogInformation("Simulator posting telemetry to {Address}{Faults}.", _http.BaseAddress,
            _injectFaults ? "" : ", with fault injection off");

        using var timer = new PeriodicTimer(Tick);

        try
        {
            // Prime the windows so the rolling stats have a baseline before anyone connects.
            for (var i = 0; i < 20; i++) await SendAsync(BuildTick(injectFaults: false), stoppingToken);

            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await SendAsync(BuildTick(_injectFaults), stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, "Simulator tick failed.");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
        finally
        {
            _http.Dispose();
        }
    }

    /// <summary>Posts one tick's packets concurrently, as a mesh of independent devices would.</summary>
    private async Task SendAsync(List<TelemetryIngestRequest> packets, CancellationToken cancellationToken)
    {
        await Task.WhenAll(packets.Select(async packet =>
        {
            try
            {
                using var response = await _http!.PostAsJsonAsync("api/telemetry/ingest", packet, Json, cancellationToken);
                if (!response.IsSuccessStatusCode)
                {
                    _logger.LogWarning("Simulated packet for {Mac} was refused with {Status}.", packet.MacAddress, (int)response.StatusCode);
                }
            }
            catch (HttpRequestException ex)
            {
                _logger.LogWarning(ex, "Simulated packet for {Mac} could not be sent.", packet.MacAddress);
            }
        }));
    }

    /// <summary>
    /// The gateway's own listening address, with a wildcard host (<c>+</c>, <c>*</c>,
    /// <c>0.0.0.0</c>, <c>[::]</c>) swapped for loopback so it can be dialled.
    /// </summary>
    private Uri OwnAddress()
    {
        var addresses = _server.Features.Get<IServerAddressesFeature>()?.Addresses ?? [];
        var chosen = addresses.FirstOrDefault(a => a.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                     ?? addresses.FirstOrDefault()
                     ?? "http://localhost:5180";

        var uri = new UriBuilder(chosen.Replace("://+", "://localhost").Replace("://*", "://localhost"));
        if (uri.Host is "0.0.0.0" or "[::]" or "::") uri.Host = "localhost";
        uri.Path = "/";
        return uri.Uri;
    }

    private List<TelemetryIngestRequest> BuildTick(bool injectFaults)
    {
        var packets = new List<TelemetryIngestRequest>();

        foreach (var profile in _registry.Profiles)
        {
            if (!_behaviours.TryGetValue(profile.MacAddress, out var behaviour)) continue;

            if (behaviour.SilentTicksRemaining > 0)
            {
                behaviour.SilentTicksRemaining--;
                continue;
            }

            if (injectFaults)
            {
                // Drop a node off the mesh for a while.
                if (_random.NextDouble() < 0.004)
                {
                    behaviour.SilentTicksRemaining = _random.Next(24, 40);
                    _logger.LogInformation("Simulating uplink loss on {Device}.", profile.DisplayName);
                    continue;
                }

                // Slow calibration drift, the kind a fixed threshold never catches.
                behaviour.Drift += (_random.NextDouble() - 0.5) * behaviour.Noise * 0.25;
                behaviour.Drift = Math.Clamp(behaviour.Drift, -behaviour.Noise * 4, behaviour.Noise * 4);
            }

            var request = new TelemetryIngestRequest
            {
                MacAddress = profile.MacAddress,
                Kind = behaviour.Kind,
                CapturedAt = DateTimeOffset.UtcNow
            };

            if (behaviour.Kind == PayloadKind.Boolean)
            {
                // A valve reports the position the command centre has put it in.
                request.BooleanValue = _commands.IsOn(profile);
            }
            else if (profile.Category == SensorCategory.PowerConsumption && !_commands.IsOn(profile))
            {
                // A stopped pump or relay draws nothing but a few watts of standby noise.
                request.NumericValue = Math.Max(0d, Math.Abs(Gaussian()) * 2d);
            }
            else
            {
                var value = behaviour.Baseline + behaviour.Drift + Gaussian() * behaviour.Noise;

                // Sharp excursion.
                if (injectFaults && _random.NextDouble() < 0.004)
                {
                    var direction = _random.NextDouble() < 0.5 ? -1 : 1;
                    value += direction * behaviour.Noise * _random.Next(6, 14);
                    _logger.LogInformation("Injected excursion on {Device}.", profile.DisplayName);
                }

                request.NumericValue = value;
            }

            packets.Add(request);
        }

        return packets;
    }

    private double Gaussian()
    {
        // Box-Muller. Uniform noise on its own does not look like a sensor.
        var u1 = 1.0 - _random.NextDouble();
        var u2 = 1.0 - _random.NextDouble();
        return Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Sin(2.0 * Math.PI * u2);
    }
}
