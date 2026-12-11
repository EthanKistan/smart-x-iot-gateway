namespace SmartX.Core.Graph;

public sealed partial class MeshGraph
{
    /// <summary>
    /// Breadth-first search from <paramref name="source"/>: which nodes it can reach, in how few
    /// hops, and through which neighbour.
    /// </summary>
    /// <remarks>
    /// A queue explores the mesh in rings: every node one hop away, then every node two hops away,
    /// and so on. The first time a node is reached is therefore by a fewest-hops route, and its
    /// parent pointer records that route. Each node and link is handled once: O(V + E).
    /// </remarks>
    public BfsResult BreadthFirst(string source, IReadOnlySet<string>? down = null)
    {
        var hops = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var parent = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var order = new List<string>();
        var examined = 0;

        if (!Contains(source) || IsDown(down, source)) return new BfsResult(source, hops, parent, order, 0);

        var start = _vertices[source].MacAddress;
        var queue = new Queue<string>();
        hops[start] = 0;
        parent[start] = null;
        queue.Enqueue(start);

        while (queue.Count > 0)
        {
            var node = queue.Dequeue();
            order.Add(node);

            foreach (var edge in _adjacency[node])
            {
                examined++;
                var next = edge.Other(node);
                if (hops.ContainsKey(next) || IsDown(down, next)) continue;

                hops[next] = hops[node] + 1;
                parent[next] = node;
                queue.Enqueue(next);
            }
        }

        return new BfsResult(start, hops, parent, order, examined);
    }

    /// <summary>
    /// Splits the working mesh into its connected parts with depth-first search. A part without
    /// the gateway is an island: its nodes may be healthy, but nothing they send can get out.
    /// </summary>
    /// <remarks>
    /// The search uses an explicit stack rather than recursion, so a long chain of relays cannot
    /// overflow the call stack. Every node is pushed once and every link examined from both ends:
    /// O(V + E). Parts are listed largest first.
    /// </remarks>
    public IReadOnlyList<IReadOnlyList<string>> ConnectedComponents(IReadOnlySet<string>? down = null)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var components = new List<IReadOnlyList<string>>();

        foreach (var vertex in _vertices.Keys)
        {
            if (seen.Contains(vertex) || IsDown(down, vertex)) continue;

            var component = new List<string>();
            var stack = new Stack<string>();
            stack.Push(vertex);
            seen.Add(vertex);

            while (stack.Count > 0)
            {
                var node = stack.Pop();
                component.Add(node);

                foreach (var edge in _adjacency[node])
                {
                    var next = edge.Other(node);
                    if (IsDown(down, next) || !seen.Add(next)) continue;
                    stack.Push(next);
                }
            }

            components.Add(component);
        }

        return components.OrderByDescending(c => c.Count).ToList();
    }

    /// <summary>
    /// Nodes whose loss would split the working mesh: single points of failure. Tarjan's
    /// depth-first algorithm, O(V + E).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The search numbers nodes in the order it discovers them (<c>disc</c>). For each node it also
    /// works out <c>low</c>: the earliest-discovered node that the node's subtree can reach by
    /// one link back up the search tree. A child whose <c>low</c> is no earlier than its parent's
    /// own number has no way round its parent, so the parent is an articulation point. The root is
    /// one only if the search had to leave it more than once.
    /// </para>
    /// <para>
    /// Written with an explicit stack of (node, link it was reached by, next link to try), so a
    /// node is "finished" when its links run out, which is when its <c>low</c> passes to its parent.
    /// </para>
    /// </remarks>
    public IReadOnlySet<string> ArticulationPoints(IReadOnlySet<string>? down = null)
    {
        var disc = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var low = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var points = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var clock = 0;

        foreach (var root in _vertices.Keys)
        {
            if (disc.ContainsKey(root) || IsDown(down, root)) continue;

            var rootChildren = 0;
            disc[root] = low[root] = clock++;
            var stack = new Stack<(string Node, MeshEdge? Via, int Next)>();
            stack.Push((root, null, 0));

            while (stack.Count > 0)
            {
                var (node, via, next) = stack.Pop();
                var links = _adjacency[node];

                if (next < links.Count)
                {
                    // Come back to this node for its next link after handling this one.
                    stack.Push((node, via, next + 1));

                    var edge = links[next];
                    if (ReferenceEquals(edge, via)) continue; // The link we arrived by is not a way round.

                    var other = edge.Other(node);
                    if (IsDown(down, other)) continue;

                    if (disc.TryGetValue(other, out var seenAt))
                    {
                        low[node] = Math.Min(low[node], seenAt); // A link back up the tree.
                    }
                    else
                    {
                        disc[other] = low[other] = clock++;
                        if (node == root) rootChildren++;
                        stack.Push((other, edge, 0));
                    }
                }
                else if (via is not null)
                {
                    // Finished this node: pass its low up to the parent, and test the parent.
                    var parent = via.Other(node);
                    low[parent] = Math.Min(low[parent], low[node]);
                    if (parent != root && low[node] >= disc[parent]) points.Add(parent);
                }
            }

            if (rootChildren > 1) points.Add(root);
        }

        return points;
    }
}
