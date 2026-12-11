using SmartX.Core.Contracts;
using SmartX.Core.Graph;
using SmartX.Core.Models;

namespace SmartX.Core.Tests;

public class MeshGraphTests
{
    private const string Gateway = SitePlan.GatewayMac;
    private const string BedA = "A4:CF:12:0B:11:01";
    private const string Canopy = "A4:CF:12:0B:11:03";
    private const string Ph = "A4:CF:12:0B:11:04";
    private const string PumpA = "A4:CF:12:0B:22:01";
    private const string PumpB = "A4:CF:12:0B:22:02";
    private const string Valve2 = "A4:CF:12:0B:33:02";
    private const string Gantry = "A4:CF:12:0B:44:01";
    private const string North = "A4:CF:12:0B:55:01";
    private const string South = "A4:CF:12:0B:55:02";

    private static readonly (string Mac, string Name, string Location, SensorCategory Category)[] Fleet =
    [
        (BedA, "Bed A Moisture", "Facility A / Zone 1 / Sub-Zone B", SensorCategory.Environmental),
        ("A4:CF:12:0B:11:02", "Bed B Moisture", "Facility A / Zone 1 / Sub-Zone B", SensorCategory.Environmental),
        (Canopy, "Canopy Temp", "Facility A / Zone 1 / Sub-Zone A", SensorCategory.Environmental),
        (Ph, "Reservoir pH", "Facility A / Zone 1 / Sub-Zone A", SensorCategory.Environmental),
        (PumpA, "Pump A Draw", "Facility A / Zone 2 / Pump Room", SensorCategory.PowerConsumption),
        (PumpB, "Pump B Draw", "Facility A / Zone 2 / Pump Room", SensorCategory.PowerConsumption),
        ("A4:CF:12:0B:22:03", "Lighting Rig", "Facility A / Zone 2 / Canopy", SensorCategory.PowerConsumption),
        ("A4:CF:12:0B:33:01", "Valve 1", "Facility A / Zone 1 / Sub-Zone B", SensorCategory.Actuator),
        (Valve2, "Valve 2", "Facility A / Zone 1 / Sub-Zone A", SensorCategory.Actuator),
        (Gantry, "Gantry Strain", "Facility B / Zone 4 / Gantry", SensorCategory.StructuralIntegrity),
        (North, "Relay North", "Facility B / Zone 4 / Mast", SensorCategory.NetworkRelay),
        (South, "Relay South", "Facility B / Zone 5 / Mast", SensorCategory.NetworkRelay),
    ];

    private static SensorProfile Profile((string Mac, string Name, string Location, SensorCategory Category) d) =>
        new() { MacAddress = d.Mac, DisplayName = d.Name, Location = d.Location, Category = d.Category };

    private static MeshGraph SeededMesh(params SensorProfile[] extra) =>
        MeshGraph.FromPositions(SitePlan.Place(Fleet.Select(Profile).Concat(extra)), SitePlan.RadioRangeMetres);

    private static HashSet<string> Set(params string[] macs) => new(macs, StringComparer.OrdinalIgnoreCase);

    private static bool Linked(MeshGraph graph, string a, string b) =>
        graph.Neighbours(a).Any(e => e.Other(a) == b);

    // ------------------------------------------------------------ building the graph

    [Fact]
    public void Links_join_only_nodes_within_radio_range()
    {
        var mesh = SeededMesh();

        Assert.Equal(13, mesh.VertexCount);
        Assert.True(Linked(mesh, Gateway, BedA));
        Assert.True(Linked(mesh, Gantry, North));
        Assert.True(Linked(mesh, Gantry, South));
        Assert.False(Linked(mesh, Gateway, Canopy));   // Out of range: relayed by Valve 2.
        Assert.False(Linked(mesh, Gateway, North));    // Facility B is across the yard.
        Assert.False(Linked(mesh, North, South));
        Assert.All(mesh.Edges, e => Assert.InRange(e.DistanceMetres, 0, SitePlan.RadioRangeMetres));
    }

    [Fact]
    public void Link_cost_grows_with_the_square_of_distance()
    {
        Assert.Equal(1, MeshGraph.LinkCost(10));
        Assert.Equal(4, MeshGraph.LinkCost(20));
        Assert.Equal(20.25, MeshGraph.LinkCost(45));
    }

    [Fact]
    public void A_link_must_join_two_different_known_nodes()
    {
        var graph = new MeshGraph([new("A", "A", "", null, false, 0, 0)]);

        Assert.Throws<ArgumentException>(() => graph.Connect("A", "A", 1));
        Assert.Throws<ArgumentException>(() => graph.Connect("A", "B", 1));
    }

    [Fact]
    public void A_node_registered_later_is_placed_beside_one_at_its_location()
    {
        var newcomer = new SensorProfile
        {
            MacAddress = "A4:CF:12:0B:44:02", DisplayName = "Gantry Tilt",
            Location = "Facility B / Zone 4 / Gantry", Category = SensorCategory.StructuralIntegrity
        };

        var mesh = SeededMesh(newcomer);

        Assert.True(Linked(mesh, newcomer.MacAddress, Gantry));
        Assert.False(Linked(mesh, newcomer.MacAddress, Gateway));
    }

    [Fact]
    public void Nodes_registered_later_never_sit_on_top_of_another()
    {
        var newcomers = Enumerable.Range(0, 6).Select(i => new SensorProfile
        {
            MacAddress = $"A4:CF:12:0B:99:0{i}", DisplayName = $"Bed {i}",
            Location = "Facility A / Zone 3 / Sub-Zone C", Category = SensorCategory.Environmental
        }).ToArray();

        var vertices = SitePlan.Place(Fleet.Select(Profile).Concat(newcomers));

        foreach (var a in vertices)
            foreach (var b in vertices.Where(v => v != a))
                Assert.True(Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2)) >= 9,
                    $"{a.DisplayName} and {b.DisplayName} overlap.");
    }

    // ------------------------------------------------------------ BFS

    [Fact]
    public void Breadth_first_search_finds_fewest_hops_to_every_node()
    {
        var reach = SeededMesh().BreadthFirst(Gateway);

        Assert.Equal(13, reach.Hops.Count);
        Assert.Equal(0, reach.Hops[Gateway]);
        Assert.Equal(1, reach.Hops[BedA]);
        Assert.Equal(2, reach.Hops[Canopy]);
        Assert.Equal(2, reach.Hops[North]);
        Assert.Equal(3, reach.Hops[Gantry]);
        Assert.Equal(Valve2, reach.Parent[Canopy]);
    }

    [Fact]
    public void Route_by_mac_walks_back_from_the_node_to_the_gateway()
    {
        var path = SeededMesh().BreadthFirst(Gateway).PathTo(Gantry);

        Assert.NotNull(path);
        Assert.Equal(4, path.Count);
        Assert.Equal(Gateway, path[0]);
        Assert.Equal(Gantry, path[^1]);
        Assert.Contains(path[2], new[] { North, South });
    }

    [Fact]
    public void A_failed_relay_is_routed_round_by_the_other_mast()
    {
        var reach = SeededMesh().BreadthFirst(Gateway, Set(North));

        Assert.False(reach.Reached(North));
        Assert.Equal(3, reach.Hops[Gantry]);
        Assert.Equal([Gateway, PumpB, South, Gantry], reach.PathTo(Gantry));
    }

    [Fact]
    public void Losing_both_relays_leaves_the_gantry_unreachable()
    {
        var reach = SeededMesh().BreadthFirst(Gateway, Set(North, South));

        Assert.False(reach.Reached(Gantry));
        Assert.Null(reach.PathTo(Gantry));
        Assert.Equal(10, reach.Hops.Count);
    }

    // ------------------------------------------------------------ DFS

    [Fact]
    public void Depth_first_search_finds_the_islands_a_failure_creates()
    {
        var mesh = SeededMesh();

        Assert.Single(mesh.ConnectedComponents());

        var parts = mesh.ConnectedComponents(Set(Valve2));
        Assert.Equal(2, parts.Count);
        Assert.Equal(10, parts[0].Count);
        Assert.Equal(new[] { Canopy, Ph }, parts[1].Order());
    }

    [Fact]
    public void Articulation_points_are_the_nodes_the_mesh_cannot_lose()
    {
        var mesh = SeededMesh();

        var points = mesh.ArticulationPoints();

        Assert.Contains(Valve2, points);      // Sub-Zone A's only way out.
        Assert.DoesNotContain(Gateway, points); // Its neighbours can still hear each other.
        Assert.DoesNotContain(North, points); // Facility B has two masts.
        Assert.DoesNotContain(South, points);

        // With one mast gone, the other becomes critical.
        Assert.Contains(South, mesh.ArticulationPoints(Set(North)));
    }

    [Fact]
    public void Articulation_points_match_removing_each_node_in_turn()
    {
        var mesh = SeededMesh();
        var baseline = mesh.ConnectedComponents().Count;

        var bruteForce = mesh.Vertices
            .Select(v => v.MacAddress)
            .Where(mac => mesh.ConnectedComponents(Set(mac)).Count > baseline)
            .Order();

        Assert.Equal(bruteForce, mesh.ArticulationPoints().Order());
    }

    // ------------------------------------------------------------ minimum spanning tree

    [Fact]
    public void Prim_and_Kruskal_agree_on_the_cheapest_backbone()
    {
        var mesh = SeededMesh();

        var prim = mesh.PrimMst(Gateway);
        var kruskal = mesh.KruskalMst();

        Assert.Equal(12, prim.Edges.Count);   // V − 1 links span 13 nodes.
        Assert.Equal(12, kruskal.Edges.Count);
        Assert.Equal(1, prim.Trees);
        Assert.Equal(prim.TotalCostMilliwatts, kruskal.TotalCostMilliwatts);
        Assert.True(prim.TotalCostMilliwatts < mesh.Edges.Sum(e => e.CostMilliwatts));
    }

    [Fact]
    public void Spanning_tree_skips_the_expensive_side_of_a_triangle()
    {
        var graph = new MeshGraph([
            new("A", "A", "", null, true, 0, 0),
            new("B", "B", "", null, false, 0, 0),
            new("C", "C", "", null, false, 0, 0)]);
        graph.Connect("A", "B", 10, 1);
        graph.Connect("B", "C", 10, 2);
        var expensive = graph.Connect("A", "C", 10, 9);

        var prim = graph.PrimMst("A");
        var kruskal = graph.KruskalMst();

        Assert.Equal(3, prim.TotalCostMilliwatts);
        Assert.DoesNotContain(expensive, prim.Edges);
        Assert.DoesNotContain(expensive, kruskal.Edges);
    }

    [Fact]
    public void A_split_mesh_gets_a_spanning_forest()
    {
        var mesh = SeededMesh();
        var down = Set(North, South);

        var prim = mesh.PrimMst(Gateway, down);
        var kruskal = mesh.KruskalMst(down);

        // 11 working nodes in two parts (the main mesh and the lone gantry) need 9 links.
        Assert.Equal(2, prim.Trees);
        Assert.Equal(2, kruskal.Trees);
        Assert.Equal(9, prim.Edges.Count);
        Assert.Equal(prim.TotalCostMilliwatts, kruskal.TotalCostMilliwatts);
        Assert.DoesNotContain(prim.Edges, e => down.Contains(e.From) || down.Contains(e.To));
    }

    [Fact]
    public void Disjoint_set_merges_groups_once()
    {
        var sets = new DisjointSet(["a", "b", "c", "d"]);

        Assert.True(sets.Union("a", "b"));
        Assert.True(sets.Union("c", "d"));
        Assert.False(sets.Union("b", "a"));
        Assert.NotEqual(sets.Find("a"), sets.Find("c"));
        Assert.True(sets.Union("b", "d"));
        Assert.Equal(sets.Find("a"), sets.Find("c"));
    }

    // ------------------------------------------------------------ the report

    [Fact]
    public void Report_marks_failed_offline_and_unreachable_nodes()
    {
        var report = new MeshReport(SeededMesh(), Gateway, failed: [North, South], offline: [Valve2]);
        var dto = report.ToDto(30);

        MeshNodeStatus StatusOf(string mac) => dto.Nodes.Single(n => n.MacAddress == mac).Status;

        Assert.Equal(MeshNodeStatus.Online, StatusOf(BedA));
        Assert.Equal(MeshNodeStatus.Failed, StatusOf(North));
        Assert.Equal(MeshNodeStatus.Offline, StatusOf(Valve2));
        Assert.Equal(MeshNodeStatus.Unreachable, StatusOf(Gantry));
        Assert.Equal(MeshNodeStatus.Unreachable, StatusOf(Canopy));
        Assert.Equal(MeshNodeStatus.Unreachable, StatusOf(Ph));
        Assert.Equal(7, dto.Reachable);
        Assert.Equal(6, dto.Down);
        Assert.Equal(2, dto.Islands.Count);
        Assert.True(dto.TreesAgree);
        Assert.All(dto.Links.Where(l => l.From == North || l.To == North), l => Assert.False(l.Active));
    }

    [Fact]
    public void Route_report_shows_the_reroute_round_a_failed_relay()
    {
        var report = new MeshReport(SeededMesh(), Gateway, failed: [North], offline: []);

        var route = report.Route(Gantry);

        Assert.NotNull(route);
        Assert.Equal(MeshNodeStatus.Online, route.Status);
        Assert.True(route.Rerouted);
        Assert.Equal(Gantry, route.FewestHops!.Stops[0].MacAddress);
        Assert.Equal(Gateway, route.FewestHops.Stops[^1].MacAddress);
        Assert.DoesNotContain(route.FewestHops.Stops, s => s.MacAddress == North);
        Assert.Contains(route.Usual!.Stops, s => s.MacAddress == North);
        Assert.Contains("Relay South", route.Note);
        Assert.NotNull(route.Backbone);
    }

    [Fact]
    public void Route_report_for_an_unknown_mac_is_null()
    {
        var report = new MeshReport(SeededMesh(), Gateway, [], []);

        Assert.Null(report.Route("00:00:00:00:00:00"));
        Assert.False(report.Route(BedA)!.Rerouted);
    }
}
