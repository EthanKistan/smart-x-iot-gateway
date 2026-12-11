namespace SmartX.Core.Graph;

/// <summary>A wireless link between two nodes, weighted by the power it takes to use.</summary>
/// <param name="CostMilliwatts">Transmit power needed to cross this link reliably.</param>
public sealed record MeshEdge(string From, string To, double DistanceMetres, double CostMilliwatts)
{
    /// <summary>The far end of this link, seen from <paramref name="mac"/>.</summary>
    public string Other(string mac) => string.Equals(mac, From, StringComparison.OrdinalIgnoreCase) ? To : From;
}

/// <summary>What a breadth-first search from one node found.</summary>
/// <param name="Hops">Fewest hops from the source to every node it reached.</param>
/// <param name="Parent">The node each one was first reached from; the source maps to null.</param>
/// <param name="Order">Nodes in the order they were visited, nearest first.</param>
/// <param name="EdgesExamined">Links looked at, which is the search's cost.</param>
public sealed record BfsResult(
    string Source,
    IReadOnlyDictionary<string, int> Hops,
    IReadOnlyDictionary<string, string?> Parent,
    IReadOnlyList<string> Order,
    int EdgesExamined)
{
    public bool Reached(string mac) => Hops.ContainsKey(mac);

    /// <summary>The fewest-hops route from the source to <paramref name="target"/>, or null if unreachable.</summary>
    public IReadOnlyList<string>? PathTo(string target)
    {
        if (!Parent.ContainsKey(target)) return null;

        // Walk the parent links back to the source, then turn the route round.
        var path = new List<string>();
        for (string? at = target; at is not null; at = Parent[at]) path.Add(at);
        path.Reverse();
        return path;
    }
}

/// <summary>
/// The Smart-X mesh as a graph: ESP32 nodes are vertices, wireless links are undirected weighted
/// edges, stored as an adjacency list.
/// </summary>
/// <remarks>
/// <para>
/// Every query takes the set of nodes that are down (failed in a simulation, or gone silent). A
/// down node is treated as removed: no route may pass through it. Nothing about the graph itself
/// changes, so one graph answers "what if" questions for any number of operators at once.
/// </para>
/// <para>
/// An adjacency list suits a mesh because each ESP32 hears only a handful of neighbours: it takes
/// O(V + E) space, and a traversal touches each link once, where an adjacency matrix would cost
/// O(V²) for both.
/// </para>
/// </remarks>
public sealed partial class MeshGraph
{
    // Path loss: the power a link needs grows with the square of its length. Calibrated so a
    // 10 m hop costs 1 mW; a 45 m hop at the edge of range costs about 20 mW.
    private const double ReferenceMetres = 10;
    private const double ReferenceMilliwatts = 1;

    private readonly Dictionary<string, MeshVertex> _vertices = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<MeshEdge>> _adjacency = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<MeshEdge> _edges = [];

    public MeshGraph(IEnumerable<MeshVertex> vertices)
    {
        ArgumentNullException.ThrowIfNull(vertices);
        foreach (var vertex in vertices)
        {
            if (!_vertices.TryAdd(vertex.MacAddress, vertex))
                throw new ArgumentException($"Node {vertex.MacAddress} appears twice.", nameof(vertices));
            _adjacency[vertex.MacAddress] = [];
        }
    }

    public IReadOnlyCollection<MeshVertex> Vertices => _vertices.Values;
    public IReadOnlyList<MeshEdge> Edges => _edges;
    public int VertexCount => _vertices.Count;

    public bool Contains(string mac) => _vertices.ContainsKey(mac);
    public MeshVertex Vertex(string mac) => _vertices[mac];
    public IReadOnlyList<MeshEdge> Neighbours(string mac) => _adjacency[mac];

    /// <summary>Links every pair of nodes within radio range of each other.</summary>
    public static MeshGraph FromPositions(IEnumerable<MeshVertex> vertices, double rangeMetres)
    {
        var graph = new MeshGraph(vertices);
        var list = graph._vertices.Values.ToList();

        for (var i = 0; i < list.Count; i++)
        {
            for (var j = i + 1; j < list.Count; j++)
            {
                var distance = Math.Sqrt(Math.Pow(list[i].X - list[j].X, 2) + Math.Pow(list[i].Y - list[j].Y, 2));
                if (distance <= rangeMetres) graph.Connect(list[i].MacAddress, list[j].MacAddress, distance);
            }
        }

        return graph;
    }

    /// <summary>The transmit power a link of this length needs.</summary>
    public static double LinkCost(double distanceMetres) =>
        Math.Round(ReferenceMilliwatts * Math.Pow(distanceMetres / ReferenceMetres, 2), 2);

    /// <summary>Adds an undirected link, costed by its length.</summary>
    public MeshEdge Connect(string from, string to, double distanceMetres) =>
        Connect(from, to, distanceMetres, LinkCost(distanceMetres));

    /// <summary>Adds an undirected link with an explicit cost.</summary>
    public MeshEdge Connect(string from, string to, double distanceMetres, double costMilliwatts)
    {
        if (!Contains(from)) throw new ArgumentException($"Unknown node {from}.", nameof(from));
        if (!Contains(to)) throw new ArgumentException($"Unknown node {to}.", nameof(to));
        if (string.Equals(from, to, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("A node cannot link to itself.", nameof(to));

        var edge = new MeshEdge(_vertices[from].MacAddress, _vertices[to].MacAddress, Math.Round(distanceMetres, 1), costMilliwatts);
        _edges.Add(edge);
        _adjacency[from].Add(edge);   // Undirected: the same link is in both lists.
        _adjacency[to].Add(edge);
        return edge;
    }

    private static bool IsDown(IReadOnlySet<string>? down, string mac) => down is not null && down.Contains(mac);
}
