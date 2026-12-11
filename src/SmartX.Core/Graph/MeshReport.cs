using System.Diagnostics;
using SmartX.Core.Contracts;

namespace SmartX.Core.Graph;

/// <summary>
/// Runs every graph algorithm over the mesh for one view of it (which nodes are failed, which
/// have gone silent) and shapes the results for the topology dashboard.
/// </summary>
/// <remarks>
/// A node is down when an operator has marked it failed or it has gone offline. Down nodes are
/// removed from every search, so the report shows what the mesh can still do without them:
/// who is reachable and in how many hops (BFS), who is cut off (DFS components), which nodes
/// the mesh cannot afford to lose (Tarjan), and the cheapest backbone (Prim, checked by Kruskal).
/// </remarks>
public sealed class MeshReport
{
    private const int TimingRuns = 5;

    private readonly MeshGraph _graph;
    private readonly string _gateway;
    private readonly IReadOnlySet<string> _failed;
    private readonly IReadOnlySet<string> _offline;
    private readonly HashSet<string> _down;

    public MeshReport(MeshGraph graph, string gatewayMac, IEnumerable<string> failed, IEnumerable<string> offline)
    {
        ArgumentNullException.ThrowIfNull(graph);
        if (!graph.Contains(gatewayMac)) throw new ArgumentException("The gateway is not in the graph.", nameof(gatewayMac));

        _graph = graph;
        _gateway = graph.Vertex(gatewayMac).MacAddress;
        _failed = new HashSet<string>(failed.Where(graph.Contains), StringComparer.OrdinalIgnoreCase);
        _offline = new HashSet<string>(offline.Where(graph.Contains), StringComparer.OrdinalIgnoreCase);
        _down = new HashSet<string>(_failed, StringComparer.OrdinalIgnoreCase);
        _down.UnionWith(_offline);

        (Reach, BfsMicroseconds) = Time(() => graph.BreadthFirst(_gateway, _down));
        (Prim, PrimMicroseconds) = Time(() => graph.PrimMst(_gateway, _down));
        (Kruskal, KruskalMicroseconds) = Time(() => graph.KruskalMst(_down));
        Components = graph.ConnectedComponents(_down);
        ArticulationPoints = graph.ArticulationPoints(_down);
    }

    public BfsResult Reach { get; }
    public SpanningForest Prim { get; }
    public SpanningForest Kruskal { get; }
    public IReadOnlyList<IReadOnlyList<string>> Components { get; }
    public IReadOnlySet<string> ArticulationPoints { get; }
    public double BfsMicroseconds { get; }
    public double PrimMicroseconds { get; }
    public double KruskalMicroseconds { get; }

    public MeshNodeStatus StatusOf(string mac) =>
        _failed.Contains(mac) ? MeshNodeStatus.Failed
        : _offline.Contains(mac) ? MeshNodeStatus.Offline
        : Reach.Reached(mac) ? MeshNodeStatus.Online
        : MeshNodeStatus.Unreachable;

    /// <summary>Working groups that do not contain the gateway.</summary>
    public IReadOnlyList<IReadOnlyList<string>> Islands =>
        Components.Where(c => !c.Contains(_gateway, StringComparer.OrdinalIgnoreCase)).ToList();

    public MeshTopologyDto ToDto(int offlineAfterSeconds)
    {
        var islands = Islands;
        var islandOf = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < islands.Count; i++)
            foreach (var mac in islands[i]) islandOf[mac] = i + 1;

        var backbone = new HashSet<MeshEdge>(Prim.Edges, ReferenceEqualityComparer.Instance);

        var nodes = _graph.Vertices
            .Select(v => new MeshNodeDto(
                v.MacAddress, v.DisplayName, v.Location, v.Category, v.IsGateway, v.X, v.Y,
                StatusOf(v.MacAddress),
                Reach.Hops.TryGetValue(v.MacAddress, out var hops) ? hops : null,
                Reach.Parent.GetValueOrDefault(v.MacAddress),
                ArticulationPoints.Contains(v.MacAddress),
                islandOf.TryGetValue(v.MacAddress, out var island) ? island : null))
            .ToList();

        var links = _graph.Edges
            .Select(e => new MeshLinkDto(
                e.From, e.To, e.DistanceMetres, e.CostMilliwatts,
                backbone.Contains(e),
                !_down.Contains(e.From) && !_down.Contains(e.To)))
            .ToList();

        return new MeshTopologyDto(
            _gateway,
            SitePlan.RadioRangeMetres,
            offlineAfterSeconds,
            nodes,
            links,
            _failed.Order(StringComparer.OrdinalIgnoreCase).ToList(),
            Reach.Hops.Count,
            _graph.VertexCount - Reach.Hops.Count,
            islands,
            ArticulationPoints.Order(StringComparer.OrdinalIgnoreCase).ToList(),
            Describe(Prim, PrimMicroseconds),
            Describe(Kruskal, KruskalMicroseconds),
            Math.Abs(Prim.TotalCostMilliwatts - Kruskal.TotalCostMilliwatts) < 0.001,
            Math.Round(links.Where(l => l.Active).Sum(l => l.CostMilliwatts), 2),
            Reach.EdgesExamined,
            Math.Round(BfsMicroseconds, 2));
    }

    /// <summary>How <paramref name="mac"/>'s data reaches the gateway, or null for an unknown node.</summary>
    public MeshRouteReportDto? Route(string mac)
    {
        if (!_graph.Contains(mac)) return null;
        var vertex = _graph.Vertex(mac);
        var status = StatusOf(vertex.MacAddress);

        var fewest = ToRoute(Reach.PathTo(vertex.MacAddress));
        var backbone = ToRoute(BackbonePath(vertex.MacAddress));

        // The same search with only the nodes that are really offline, to show what a simulated
        // failure changed.
        var usualReach = _graph.BreadthFirst(_gateway, _offline);
        var usual = ToRoute(usualReach.PathTo(vertex.MacAddress));

        var rerouted = _failed.Count > 0 && fewest is not null && usual is not null &&
            !fewest.Stops.Select(s => s.MacAddress).SequenceEqual(usual.Stops.Select(s => s.MacAddress));

        return new MeshRouteReportDto(
            vertex.MacAddress, vertex.DisplayName, status, fewest, backbone, usual, rerouted,
            Explain(vertex, status, fewest, usual, rerouted));
    }

    private string Explain(MeshVertex vertex, MeshNodeStatus status, MeshRouteDto? fewest, MeshRouteDto? usual, bool rerouted)
    {
        if (vertex.IsGateway) return "This is the gateway; every route ends here.";

        return status switch
        {
            MeshNodeStatus.Failed => $"{vertex.DisplayName} is marked as failed, so it sends nothing and relays nothing.",
            MeshNodeStatus.Offline => $"{vertex.DisplayName} has gone silent, so it is treated as down.",
            MeshNodeStatus.Unreachable => $"{vertex.DisplayName} is working, but every route to the gateway passes through a node that is down.",
            _ when rerouted =>
                $"The usual route goes through {string.Join(" and ", DownOn(usual!))}, which is down. " +
                $"Traffic now goes through {string.Join(" and ", Detour(fewest!, usual!))}: " +
                $"{fewest!.Hops} hops and {fewest.CostMilliwatts:0.##} mW, against {usual!.Hops} hops and {usual.CostMilliwatts:0.##} mW usually.",
            _ => $"{fewest!.Hops} hop{(fewest.Hops == 1 ? "" : "s")} to the gateway.",
        };
    }

    private IEnumerable<string> DownOn(MeshRouteDto route) =>
        route.Stops.Where(s => _failed.Contains(s.MacAddress)).Select(s => s.DisplayName);

    /// <summary>Relaying nodes on the new route that the usual route did not use.</summary>
    private static IEnumerable<string> Detour(MeshRouteDto now, MeshRouteDto usual) =>
        now.Stops.Skip(1).SkipLast(1)
            .Where(s => !usual.Stops.Any(u => u.MacAddress == s.MacAddress))
            .Select(s => s.DisplayName);

    /// <summary>The route from the gateway to <paramref name="mac"/> using only backbone links.</summary>
    private IReadOnlyList<string>? BackbonePath(string mac)
    {
        // A tree has exactly one route between two nodes; a BFS over the tree's links finds it.
        var tree = new MeshGraph(_graph.Vertices);
        foreach (var edge in Prim.Edges) tree.Connect(edge.From, edge.To, edge.DistanceMetres, edge.CostMilliwatts);
        return tree.BreadthFirst(_gateway, _down).PathTo(mac);
    }

    /// <summary>A gateway-first path, turned round to read node first, with its power cost.</summary>
    private MeshRouteDto? ToRoute(IReadOnlyList<string>? gatewayFirst)
    {
        if (gatewayFirst is null) return null;

        var stops = gatewayFirst.Reverse().ToList();
        double cost = 0;
        for (var i = 1; i < stops.Count; i++)
        {
            cost += _graph.Neighbours(stops[i - 1])
                .First(e => string.Equals(e.Other(stops[i - 1]), stops[i], StringComparison.OrdinalIgnoreCase))
                .CostMilliwatts;
        }

        return new MeshRouteDto(
            stops.Select(m => new RouteStopDto(m, _graph.Vertex(m).DisplayName)).ToList(),
            stops.Count - 1,
            Math.Round(cost, 2));
    }

    private static SpanningTreeDto Describe(SpanningForest forest, double microseconds) =>
        new(forest.Algorithm, forest.Edges.Count, forest.TotalCostMilliwatts, forest.Trees, forest.EdgesConsidered,
            Math.Round(microseconds, 2));

    /// <summary>Runs the work a few times and keeps the fastest, so one slow run is not reported.</summary>
    private static (T Result, double Microseconds) Time<T>(Func<T> work)
    {
        var result = work();
        var best = double.MaxValue;
        var clock = new Stopwatch();
        for (var i = 0; i < TimingRuns; i++)
        {
            clock.Restart();
            work();
            best = Math.Min(best, clock.Elapsed.TotalMicroseconds);
        }
        return (result, best);
    }
}
