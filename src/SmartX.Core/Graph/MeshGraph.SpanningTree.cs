namespace SmartX.Core.Graph;

/// <summary>
/// The cheapest set of links that keeps every working node connected: one tree per connected
/// part of the mesh, so a forest when the mesh is split.
/// </summary>
/// <param name="Algorithm">"Prim" or "Kruskal".</param>
/// <param name="TotalCostMilliwatts">Power the chosen links need between them.</param>
/// <param name="Trees">Separate trees in the forest; 1 when the working mesh is in one piece.</param>
/// <param name="EdgesConsidered">Links the algorithm weighed up, which is its cost.</param>
public sealed record SpanningForest(
    string Algorithm,
    IReadOnlyList<MeshEdge> Edges,
    double TotalCostMilliwatts,
    int Trees,
    int EdgesConsidered);

public sealed partial class MeshGraph
{
    /// <summary>
    /// Prim's algorithm: grows the power-efficient backbone outward from <paramref name="root"/>,
    /// always adding the cheapest link from the tree to a node not yet in it.
    /// </summary>
    /// <remarks>
    /// The candidate links wait in a min-heap (<see cref="PriorityQueue{TElement,TPriority}"/>, which is four-ary)
    /// keyed by power, so the cheapest comes out in O(log E). A link whose far end has already
    /// joined is stale and skipped when it surfaces, rather than searched for and removed. Overall
    /// O(E log E), which is O(E log V) because E &lt; V². Once the root's part is spanned, the
    /// search restarts from any node still left, giving a forest when the mesh is split.
    /// </remarks>
    public SpanningForest PrimMst(string root, IReadOnlySet<string>? down = null)
    {
        var inTree = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var chosen = new List<MeshEdge>();
        var heap = new PriorityQueue<MeshEdge, double>();
        var considered = 0;
        var trees = 0;

        var starts = _vertices.Keys.Where(v => !IsDown(down, v)).ToList();
        if (Contains(root) && !IsDown(down, root))
        {
            // The gateway first, so the backbone grows from where the traffic is going.
            starts.Remove(_vertices[root].MacAddress);
            starts.Insert(0, _vertices[root].MacAddress);
        }

        foreach (var start in starts)
        {
            if (inTree.Contains(start)) continue;
            trees++;
            Join(start);

            while (heap.TryDequeue(out var edge, out _))
            {
                considered++;
                var from = inTree.Contains(edge.From);
                var to = inTree.Contains(edge.To);
                if (from && to) continue; // Stale: both ends already joined by a cheaper route.

                chosen.Add(edge);
                Join(from ? edge.To : edge.From);
            }
        }

        return new SpanningForest("Prim", chosen, Total(chosen), trees, considered);

        void Join(string node)
        {
            inTree.Add(node);
            foreach (var edge in _adjacency[node])
            {
                var other = edge.Other(node);
                if (!inTree.Contains(other) && !IsDown(down, other)) heap.Enqueue(edge, edge.CostMilliwatts);
            }
        }
    }

    /// <summary>
    /// Kruskal's algorithm, kept as an independent check on <see cref="PrimMst"/>: two different
    /// methods must arrive at the same minimum total power.
    /// </summary>
    /// <remarks>
    /// Takes every working link cheapest first, and keeps it unless its ends are already
    /// connected, which a <see cref="DisjointSet"/> answers in near-constant time. The sort
    /// dominates: O(E log E).
    /// </remarks>
    public SpanningForest KruskalMst(IReadOnlySet<string>? down = null)
    {
        var working = _vertices.Keys.Where(v => !IsDown(down, v)).ToList();
        var sets = new DisjointSet(working);
        var chosen = new List<MeshEdge>();
        var considered = 0;

        var candidates = _edges
            .Where(e => !IsDown(down, e.From) && !IsDown(down, e.To))
            .OrderBy(e => e.CostMilliwatts);

        foreach (var edge in candidates)
        {
            considered++;
            if (sets.Union(edge.From, edge.To)) chosen.Add(edge);
            if (chosen.Count == working.Count - 1) break; // A single tree is complete.
        }

        return new SpanningForest("Kruskal", chosen, Total(chosen), working.Count - chosen.Count, considered);
    }

    private static double Total(List<MeshEdge> edges) => Math.Round(edges.Sum(e => e.CostMilliwatts), 2);
}

/// <summary>
/// Union-find over node MACs: which group each node is in, with path compression and union by
/// rank so both operations are almost constant time.
/// </summary>
public sealed class DisjointSet
{
    private readonly Dictionary<string, string> _parent = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> _rank = new(StringComparer.OrdinalIgnoreCase);

    public DisjointSet(IEnumerable<string> items)
    {
        foreach (var item in items)
        {
            _parent[item] = item;
            _rank[item] = 0;
        }
    }

    /// <summary>The representative of the item's group.</summary>
    public string Find(string item)
    {
        var root = item;
        while (_parent[root] != root) root = _parent[root];

        // Path compression: point everything on the way straight at the root.
        while (_parent[item] != root)
        {
            var next = _parent[item];
            _parent[item] = root;
            item = next;
        }

        return root;
    }

    /// <summary>Merges the two items' groups. False if they were already one group.</summary>
    public bool Union(string a, string b)
    {
        var rootA = Find(a);
        var rootB = Find(b);
        if (rootA == rootB) return false;

        // Hang the shallower tree under the deeper one, so trees stay flat.
        if (_rank[rootA] < _rank[rootB]) (rootA, rootB) = (rootB, rootA);
        _parent[rootB] = rootA;
        if (_rank[rootA] == _rank[rootB]) _rank[rootA]++;
        return true;
    }
}
