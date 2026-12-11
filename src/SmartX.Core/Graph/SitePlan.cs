using SmartX.Core.Models;

namespace SmartX.Core.Graph;

/// <summary>One ESP32 (or the gateway) placed on the site plan, in metres.</summary>
public sealed record MeshVertex(
    string MacAddress,
    string DisplayName,
    string Location,
    SensorCategory? Category,
    bool IsGateway,
    double X,
    double Y);

/// <summary>
/// Where each node sits on the site, and so which nodes can hear each other.
/// </summary>
/// <remarks>
/// The graph's edges are not configured by hand: two nodes share a wireless link when they are
/// within <see cref="RadioRangeMetres"/> of each other, like ESP32s in a real mesh. The seeded
/// fleet has fixed positions chosen so the mesh has the shapes worth demonstrating:
/// <list type="bullet">
/// <item>Facility B is only reachable through the two relay masts, by two independent paths.</item>
/// <item>Sub-Zone A's sensors are out of the gateway's range and reach it through Valve 2's
/// controller, which makes Valve 2 a single point of failure.</item>
/// </list>
/// A node registered later is placed beside a node at the same location, or near the gateway.
/// </remarks>
public static class SitePlan
{
    /// <summary>The gateway is a vertex too; it has no sensor profile, so it gets its own MAC.</summary>
    public const string GatewayMac = "A4:CF:12:0B:00:00";
    public const string GatewayName = "Smart-X Gateway";

    /// <summary>Reliable ESP32 range through greenhouse glass and steel, in metres.</summary>
    public const double RadioRangeMetres = 45;

    /// <summary>How close a newly placed node may sit to any other.</summary>
    private const double MinimumSpacingMetres = 9;

    private static readonly (double X, double Y) GatewayPosition = (50, 50);

    private static readonly Dictionary<string, (double X, double Y)> KnownPositions = new(StringComparer.OrdinalIgnoreCase)
    {
        // Facility A / Zone 1 / Sub-Zone A: beyond the gateway's range, relayed by Valve 2.
        ["A4:CF:12:0B:11:03"] = (10, 12),   // Canopy Temp
        ["A4:CF:12:0B:11:04"] = (8, 30),    // Reservoir pH
        ["A4:CF:12:0B:33:02"] = (32, 35),   // Valve 2
        // Facility A / Zone 1 / Sub-Zone B.
        ["A4:CF:12:0B:11:01"] = (55, 20),   // Bed A Moisture
        ["A4:CF:12:0B:11:02"] = (68, 22),   // Bed B Moisture
        ["A4:CF:12:0B:33:01"] = (62, 30),   // Valve 1
        // Facility A / Zone 2.
        ["A4:CF:12:0B:22:01"] = (80, 55),   // Pump A Draw
        ["A4:CF:12:0B:22:02"] = (88, 62),   // Pump B Draw
        ["A4:CF:12:0B:22:03"] = (45, 80),   // Lighting Rig
        // Facility B: across the yard, reached through the relay masts.
        ["A4:CF:12:0B:55:01"] = (120, 40),  // Relay North
        ["A4:CF:12:0B:55:02"] = (125, 85),  // Relay South
        ["A4:CF:12:0B:44:01"] = (160, 60),  // Gantry Strain
    };

    /// <summary>The gateway plus every registered node, each with a position.</summary>
    public static IReadOnlyList<MeshVertex> Place(IEnumerable<SensorProfile> profiles)
    {
        ArgumentNullException.ThrowIfNull(profiles);

        var vertices = new List<MeshVertex>
        {
            new(GatewayMac, GatewayName, "Facility A / Plant Room", null, true, GatewayPosition.X, GatewayPosition.Y)
        };

        // Known nodes first, so a later node can be placed beside one of them.
        var ordered = profiles
            .OrderBy(p => KnownPositions.ContainsKey(p.MacAddress) ? 0 : 1)
            .ThenBy(p => p.MacAddress, StringComparer.OrdinalIgnoreCase);

        foreach (var profile in ordered)
        {
            var (x, y) = KnownPositions.TryGetValue(profile.MacAddress, out var known)
                ? known
                : PlaceNewNode(profile, vertices);
            vertices.Add(new MeshVertex(profile.MacAddress, profile.DisplayName, profile.Location, profile.Category, false, x, y));
        }

        return vertices;
    }

    /// <summary>
    /// A node without a surveyed position goes beside the node whose location matches its own
    /// most closely ("Facility A / Zone 1" beats "Facility A"), or beside the gateway. It is
    /// moved round that node until it is clear of every other node, so labels never stack.
    /// </summary>
    private static (double X, double Y) PlaceNewNode(SensorProfile profile, List<MeshVertex> placed)
    {
        // OrderBy is stable, so on a tie the gateway (placed first) is the anchor.
        var anchor = placed.OrderByDescending(v => SharedDepth(v.Location, profile.Location)).First();

        for (var ring = 0; ring < 6; ring++)
        {
            var radius = 10 + ring * 5;
            for (var step = 0; step < 8; step++)
            {
                var angle = step * Math.PI / 4 + ring * 0.4;
                var x = Math.Round(anchor.X + radius * Math.Cos(angle), 1);
                var y = Math.Round(anchor.Y + radius * Math.Sin(angle), 1);
                if (placed.All(v => Math.Sqrt(Math.Pow(v.X - x, 2) + Math.Pow(v.Y - y, 2)) >= MinimumSpacingMetres))
                    return (x, y);
            }
        }

        return (anchor.X + 10, anchor.Y + 10);
    }

    /// <summary>How many leading location segments two locations share.</summary>
    private static int SharedDepth(string a, string b)
    {
        var left = a.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var right = b.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var depth = 0;
        while (depth < left.Length && depth < right.Length &&
               string.Equals(left[depth], right[depth], StringComparison.OrdinalIgnoreCase)) depth++;
        return depth;
    }
}
