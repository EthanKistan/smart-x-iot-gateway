namespace SmartX.Core.Topology;

/// <summary>
/// Tiers are ordered shallowest-first. The validator enforces that a child's tier is
/// strictly greater than its parent's, which is what makes "a Zone inside a Node" a
/// detectable configuration error rather than a silently accepted one.
/// </summary>
public enum DeploymentTier
{
    Gateway = 0,
    Facility = 1,
    Zone = 2,
    SubZone = 3,
    Node = 4
}

/// <summary>
/// One level of the deployment hierarchy, e.g. Facility A -&gt; Zone 1 -&gt; Sub-Zone B -&gt; Node.
/// The structure is recursive by definition: every node may itself contain children.
/// </summary>
public sealed class DeploymentNode
{
    private readonly List<DeploymentNode> _children = [];

    public DeploymentNode(string name, DeploymentTier tier, int powerBudgetMilliwatts = 0)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        Name = name;
        Tier = tier;
        PowerBudgetMilliwatts = powerBudgetMilliwatts;
    }

    public string Name { get; }
    public DeploymentTier Tier { get; }

    /// <summary>Milliwatt allowance this branch may draw. A child may never exceed its parent.</summary>
    public int PowerBudgetMilliwatts { get; set; }

    /// <summary>MAC address when this node is a physical device; null for container tiers.</summary>
    public string? MacAddress { get; set; }

    public IReadOnlyList<DeploymentNode> Children => _children;

    public DeploymentNode AddChild(DeploymentNode child)
    {
        ArgumentNullException.ThrowIfNull(child);
        _children.Add(child);
        return this;
    }

    public DeploymentNode AddChild(string name, DeploymentTier tier, int powerBudgetMilliwatts = 0)
    {
        var child = new DeploymentNode(name, tier, powerBudgetMilliwatts);
        _children.Add(child);
        return child;
    }
}
