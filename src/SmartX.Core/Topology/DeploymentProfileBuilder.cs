using SmartX.Core.Models;

namespace SmartX.Core.Topology;

/// <summary>
/// Turns the flat "Facility A / Zone 1 / Sub-Zone B" location strings carried on each
/// registration into the nested tree the recursive validator walks.
/// </summary>
public static class DeploymentProfileBuilder
{
    private const int GatewayBudgetMilliwatts = 250_000;

    public static DeploymentNode Build(IEnumerable<SensorProfile> profiles)
    {
        ArgumentNullException.ThrowIfNull(profiles);

        var root = new DeploymentNode("Smart-X Gateway", DeploymentTier.Gateway, GatewayBudgetMilliwatts);

        foreach (var profile in profiles)
        {
            var segments = profile.Location
                .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

            var cursor = root;
            for (var depth = 0; depth < segments.Length; depth++)
            {
                var tier = TierAtDepth(depth);
                cursor = FindOrAddChild(cursor, segments[depth], tier);
            }

            var leaf = new DeploymentNode(profile.DisplayName, DeploymentTier.Node, EstimateBudget(profile.Category))
            {
                MacAddress = profile.MacAddress
            };
            cursor.AddChild(leaf);
        }

        return root;
    }

    private static DeploymentNode FindOrAddChild(DeploymentNode parent, string name, DeploymentTier tier)
    {
        foreach (var child in parent.Children)
        {
            if (string.Equals(child.Name, name, StringComparison.OrdinalIgnoreCase)) return child;
        }

        return parent.AddChild(name, tier);
    }

    private static DeploymentTier TierAtDepth(int depth) => depth switch
    {
        0 => DeploymentTier.Facility,
        1 => DeploymentTier.Zone,
        _ => DeploymentTier.SubZone
    };

    private static int EstimateBudget(SensorCategory category) => category switch
    {
        SensorCategory.PowerConsumption => 600,
        SensorCategory.Actuator => 2_400,
        SensorCategory.NetworkRelay => 900,
        SensorCategory.StructuralIntegrity => 350,
        _ => 250
    };
}
