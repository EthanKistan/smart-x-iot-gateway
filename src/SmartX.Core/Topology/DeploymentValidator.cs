using System.Text;

namespace SmartX.Core.Topology;

public sealed record ValidationIssue(string Path, string Rule, string Detail, bool IsFatal);

public sealed record ValidationReport(
    bool IsValid,
    int NodesVisited,
    int MaxDepthReached,
    IReadOnlyList<ValidationIssue> Issues,
    IReadOnlyList<string> LeafPaths);

/// <summary>
/// Recursive validator for multi-tier deployment profiles.
/// </summary>
/// <remarks>
/// The profile is a tree of unbounded depth, so each call checks one node against what it
/// inherited from its ancestors and then recurses into its children. Two guards keep a
/// malformed profile from taking the process down: a depth ceiling, and an ancestor set that
/// catches a branch pointing back at itself.
/// </remarks>
public static class DeploymentValidator
{
    public const int MaxDepth = 32;

    public static ValidationReport Validate(DeploymentNode root)
    {
        ArgumentNullException.ThrowIfNull(root);

        var issues = new List<ValidationIssue>();
        var leafPaths = new List<string>();
        var ancestors = new HashSet<DeploymentNode>(ReferenceEqualityComparer.Instance);
        var visited = 0;
        var deepest = 0;

        Descend(root, parent: null, path: root.Name, depth: 0,
            inheritedBudget: root.PowerBudgetMilliwatts <= 0 ? int.MaxValue : root.PowerBudgetMilliwatts,
            ancestors, issues, leafPaths, ref visited, ref deepest);

        return new ValidationReport(
            IsValid: !issues.Any(i => i.IsFatal),
            NodesVisited: visited,
            MaxDepthReached: deepest,
            Issues: issues,
            LeafPaths: leafPaths);
    }

    private static void Descend(
        DeploymentNode node,
        DeploymentNode? parent,
        string path,
        int depth,
        int inheritedBudget,
        HashSet<DeploymentNode> ancestors,
        List<ValidationIssue> issues,
        List<string> leafPaths,
        ref int visited,
        ref int deepest)
    {
        visited++;
        if (depth > deepest) deepest = depth;

        if (depth >= MaxDepth)
        {
            issues.Add(new ValidationIssue(path, "MaxDepth",
                $"Descent stopped at depth {depth}; profile exceeds the {MaxDepth}-tier limit.", true));
            return;
        }

        if (!ancestors.Add(node))
        {
            issues.Add(new ValidationIssue(path, "Cycle",
                "This node already appears on its own ancestor path.", true));
            return;
        }

        // Tiers must strictly deepen, so a Zone can never end up inside a Node.
        if (parent is not null && (int)node.Tier <= (int)parent.Tier)
        {
            issues.Add(new ValidationIssue(path, "TierOrder",
                $"A {node.Tier} may not sit inside a {parent.Tier}.", true));
        }

        // A branch may not be allocated more power than its parent holds.
        var budget = node.PowerBudgetMilliwatts <= 0 ? inheritedBudget : node.PowerBudgetMilliwatts;
        if (budget > inheritedBudget)
        {
            issues.Add(new ValidationIssue(path, "PowerBudget",
                $"Allocates {budget} mW but the parent branch only holds {inheritedBudget} mW.", true));
            budget = inheritedBudget;
        }

        // Base case. Leaves are the physical devices, so this is where identity is checked.
        if (node.Children.Count == 0)
        {
            leafPaths.Add(path);

            if (node.Tier != DeploymentTier.Node)
            {
                issues.Add(new ValidationIssue(path, "EmptyContainer",
                    $"{node.Tier} '{node.Name}' contains no devices.", false));
            }
            else if (string.IsNullOrWhiteSpace(node.MacAddress))
            {
                issues.Add(new ValidationIssue(path, "MissingMac",
                    "Leaf node has no MAC address, so telemetry cannot be attributed to it.", true));
            }

            ancestors.Remove(node);
            return;
        }

        // Sibling names must be unique, otherwise a path stops identifying a single node.
        var duplicates = node.Children
            .GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Count() > 1)
            .Select(g => g.Key);

        foreach (var duplicate in duplicates)
        {
            issues.Add(new ValidationIssue(path, "DuplicateSibling",
                $"'{duplicate}' appears more than once directly under this branch.", true));
        }

        // The per-child check above stops one device exceeding its branch. This stops the
        // devices together exceeding it: what the branch actually draws is the recursive sum of
        // every leaf beneath it, which no single comparison with the parent can see.
        var demand = PowerDemand(node);
        if (demand > budget)
        {
            issues.Add(new ValidationIssue(path, "PowerDemand",
                $"Devices under this branch draw {demand} mW in total but it only holds {budget} mW.", true));
        }

        foreach (var child in node.Children)
        {
            Descend(child, node, $"{path} -> {child.Name}", depth + 1, budget,
                ancestors, issues, leafPaths, ref visited, ref deepest);
        }

        ancestors.Remove(node);
    }

    /// <summary>Depth-first search for the path to a MAC address; null if it isn't here.</summary>
    public static string? FindPathToDevice(DeploymentNode node, string macAddress)
    {
        ArgumentNullException.ThrowIfNull(node);

        if (string.Equals(node.MacAddress, macAddress, StringComparison.OrdinalIgnoreCase))
        {
            return node.Name;
        }

        foreach (var child in node.Children)
        {
            var suffix = FindPathToDevice(child, macAddress);
            if (suffix is not null) return $"{node.Name} -> {suffix}";
        }

        return null;
    }

    /// <summary>
    /// Total milliwatts drawn by the physical devices beneath a branch. Base case: a leaf draws
    /// its own allowance. Otherwise: the sum of what each child branch draws.
    /// </summary>
    public static long PowerDemand(DeploymentNode node)
    {
        ArgumentNullException.ThrowIfNull(node);

        if (node.Children.Count == 0)
        {
            return node.Tier == DeploymentTier.Node ? Math.Max(0, node.PowerBudgetMilliwatts) : 0;
        }

        var total = 0L;
        foreach (var child in node.Children) total += PowerDemand(child);
        return total;
    }

    /// <summary>Recursively counts the physical devices beneath a branch.</summary>
    public static int CountDevices(DeploymentNode node)
    {
        ArgumentNullException.ThrowIfNull(node);

        if (node.Children.Count == 0)
        {
            return string.IsNullOrWhiteSpace(node.MacAddress) ? 0 : 1;
        }

        var total = 0;
        foreach (var child in node.Children) total += CountDevices(child);
        return total;
    }

    /// <summary>Renders the profile as an indented tree for the diagnostics panel.</summary>
    public static string Render(DeploymentNode root)
    {
        var builder = new StringBuilder();
        RenderNode(root, 0, builder);
        return builder.ToString();
    }

    private static void RenderNode(DeploymentNode node, int depth, StringBuilder builder)
    {
        builder.Append(new string(' ', depth * 2))
               .Append(depth == 0 ? "" : "└ ")
               .Append(node.Name)
               .Append(" [").Append(node.Tier).Append(']');

        if (!string.IsNullOrWhiteSpace(node.MacAddress)) builder.Append(" ").Append(node.MacAddress);
        builder.AppendLine();

        foreach (var child in node.Children) RenderNode(child, depth + 1, builder);
    }
}
