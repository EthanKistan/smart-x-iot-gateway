namespace SmartX.Core.Trees;

/// <summary>What a range query cost, so the saving over a linear scan can be shown, not claimed.</summary>
/// <param name="NodesVisited">Tree nodes the query actually entered.</param>
/// <param name="NodeCount">Distinct keys in the tree.</param>
/// <param name="ItemCount">Values in the tree (a key can hold several).</param>
/// <param name="Height">Levels from the root to the deepest leaf.</param>
/// <param name="Returned">Values the query returned.</param>
public readonly record struct TreeQueryStats(int NodesVisited, int NodeCount, int ItemCount, int Height, int Returned);

/// <summary>The values a range query found, oldest first, and what finding them cost.</summary>
public sealed record TreeRangeResult<TKey, TValue>(IReadOnlyList<KeyValuePair<TKey, TValue>> Items, TreeQueryStats Stats);

/// <summary>
/// A self-balancing binary search tree (AVL), written for Smart-X's timestamped telemetry.
/// </summary>
/// <remarks>
/// <para>
/// Every node keeps keys smaller than its own on the left and larger on the right. Telemetry
/// arrives almost in time order, which would turn a plain binary search tree into one long
/// right-leaning chain where every search is a linear scan. An AVL tree prevents that: after
/// each insert or delete it checks, on the way back up, that no node's two subtrees differ in
/// height by more than one, and fixes any that do with a single or double rotation. The height
/// therefore stays below about 1.44·log₂(n): roughly 22 levels for 40,000 readings.
/// </para>
/// <para>
/// <b>Range queries</b> (<see cref="RangeQuery"/>) walk only the part of the tree that can hold
/// keys in the window. At each node one comparison rules out a whole subtree: if the key is
/// before the window nothing on its left can match, and if it is after the window nothing on
/// its right can. The cost is O(log n + k) for k results, instead of O(n) for a scan.
/// </para>
/// <para>
/// <b>Equal keys.</b> Two readings can carry the same timestamp (a fast burst). Each node holds a
/// small list of values, so both are kept, in the order they arrived, under one key.
/// </para>
/// <para>
/// <b>Counting.</b> Each node also stores how many values sit in its subtree. That lets
/// <see cref="CountInRange"/> answer "how many readings between 14:00 and 16:00?" in O(log n)
/// without collecting them, and keeps <see cref="Count"/> O(1).
/// </para>
/// <para>Not thread-safe; callers that share a tree lock around it.</para>
/// </remarks>
public sealed class AvlTree<TKey, TValue> where TKey : IComparable<TKey>
{
    private sealed class Node(TKey key, TValue value)
    {
        public TKey Key = key;
        public List<TValue> Values = [value];
        public Node? Left;
        public Node? Right;
        public int Height = 1; // A leaf has height 1, an empty subtree 0.
        public int Size = 1;   // Values in this subtree, counting every value at every key.
    }

    private Node? _root;

    /// <summary>Total values stored.</summary>
    public int Count => SizeOf(_root);

    /// <summary>Distinct keys stored.</summary>
    public int NodeCount { get; private set; }

    /// <summary>Levels from the root to the deepest leaf; 0 when empty.</summary>
    public int Height => HeightOf(_root);

    // ------------------------------------------------------------------ insert

    /// <summary>Adds a value under <paramref name="key"/>. O(log n).</summary>
    public void Add(TKey key, TValue value) => _root = Insert(_root, key, value);

    private Node Insert(Node? node, TKey key, TValue value)
    {
        if (node is null)
        {
            NodeCount++;
            return new Node(key, value);
        }

        var cmp = key.CompareTo(node.Key);
        if (cmp < 0) node.Left = Insert(node.Left, key, value);
        else if (cmp > 0) node.Right = Insert(node.Right, key, value);
        else
        {
            node.Values.Add(value); // Same key: keep both, in arrival order. Shape is unchanged.
            node.Size++;
            return node;
        }

        return Rebalance(node);
    }

    // ------------------------------------------------------------------ delete

    /// <summary>Removes every value stored under <paramref name="key"/>. O(log n).</summary>
    public bool Remove(TKey key)
    {
        var removed = false;
        _root = Delete(_root, key, ref removed);
        if (removed) NodeCount--;
        return removed;
    }

    private Node? Delete(Node? node, TKey key, ref bool removed)
    {
        if (node is null) return null;

        var cmp = key.CompareTo(node.Key);
        if (cmp < 0) node.Left = Delete(node.Left, key, ref removed);
        else if (cmp > 0) node.Right = Delete(node.Right, key, ref removed);
        else
        {
            removed = true;
            if (node.Left is null) return node.Right;
            if (node.Right is null) return node.Left;

            // Two children: take the in-order successor (the smallest key on the right), move it
            // into this node's place, and unlink it from the right subtree.
            var successor = node.Right;
            while (successor.Left is not null) successor = successor.Left;
            node.Key = successor.Key;
            node.Values = successor.Values;
            node.Right = DetachMin(node.Right);
        }

        return Rebalance(node);
    }

    private static Node? DetachMin(Node node)
    {
        if (node.Left is null) return node.Right;
        node.Left = DetachMin(node.Left);
        return Rebalance(node);
    }

    /// <summary>
    /// Removes and returns the single oldest value: the first value at the smallest key.
    /// Used to trim a series to its capacity. O(log n).
    /// </summary>
    public bool TryRemoveOldest(out TKey key, out TValue value)
    {
        if (_root is null)
        {
            key = default!;
            value = default!;
            return false;
        }

        _root = RemoveOldest(_root, out key, out value);
        return true;
    }

    private Node? RemoveOldest(Node node, out TKey key, out TValue value)
    {
        if (node.Left is not null)
        {
            node.Left = RemoveOldest(node.Left, out key, out value);
            return Rebalance(node);
        }

        key = node.Key;
        value = node.Values[0];
        if (node.Values.Count > 1)
        {
            node.Values.RemoveAt(0);
            node.Size--;
            return node;
        }

        // The smallest node has no left child, so its right subtree (at most one node, by the
        // balance rule) takes its place.
        NodeCount--;
        return node.Right;
    }

    // ------------------------------------------------------------------ lookups

    /// <summary>The values stored under <paramref name="key"/>, or an empty list. O(log n).</summary>
    public IReadOnlyList<TValue> Find(TKey key)
    {
        var node = _root;
        while (node is not null)
        {
            var cmp = key.CompareTo(node.Key);
            if (cmp == 0) return node.Values;
            node = cmp < 0 ? node.Left : node.Right;
        }
        return [];
    }

    /// <summary>The smallest key, if any. O(log n): follow left links.</summary>
    public bool TryGetMin(out TKey key)
    {
        var node = _root;
        if (node is null) { key = default!; return false; }
        while (node.Left is not null) node = node.Left;
        key = node.Key;
        return true;
    }

    /// <summary>The largest key, if any. O(log n): follow right links.</summary>
    public bool TryGetMax(out TKey key)
    {
        var node = _root;
        if (node is null) { key = default!; return false; }
        while (node.Right is not null) node = node.Right;
        key = node.Key;
        return true;
    }

    // ------------------------------------------------------------------ range queries

    /// <summary>
    /// Every value with a key in [<paramref name="from"/>, <paramref name="to"/>], oldest first,
    /// with what the search cost. O(log n + k).
    /// </summary>
    public TreeRangeResult<TKey, TValue> RangeQuery(TKey from, TKey to)
    {
        var items = new List<KeyValuePair<TKey, TValue>>();
        var visited = 0;
        if (from.CompareTo(to) <= 0) Collect(_root, from, to, items, ref visited);
        return new TreeRangeResult<TKey, TValue>(items, new TreeQueryStats(visited, NodeCount, Count, Height, items.Count));
    }

    // An in-order walk (left, node, right) that never enters a subtree which cannot hold a key
    // in the window. Visiting left before right is what makes the results come out sorted.
    private static void Collect(Node? node, TKey from, TKey to, List<KeyValuePair<TKey, TValue>> items, ref int visited)
    {
        if (node is null) return;
        visited++;

        var afterFrom = node.Key.CompareTo(from); // > 0: smaller keys may still be in range.
        var beforeTo = node.Key.CompareTo(to);    // < 0: larger keys may still be in range.

        if (afterFrom > 0) Collect(node.Left, from, to, items, ref visited);
        if (afterFrom >= 0 && beforeTo <= 0)
        {
            foreach (var value in node.Values) items.Add(new(node.Key, value));
        }
        if (beforeTo < 0) Collect(node.Right, from, to, items, ref visited);
    }

    /// <summary>
    /// How many values have a key in [<paramref name="from"/>, <paramref name="to"/>], without
    /// collecting them. O(log n), using the subtree sizes.
    /// </summary>
    public int CountInRange(TKey from, TKey to) =>
        from.CompareTo(to) > 0 ? 0 : CountAtMost(to) - CountBelow(from);

    // Values with key < bound. At each node, if the key is below the bound, the whole left
    // subtree and this node's values count, and the search continues right; otherwise left.
    private int CountBelow(TKey bound)
    {
        var count = 0;
        var node = _root;
        while (node is not null)
        {
            if (node.Key.CompareTo(bound) < 0)
            {
                count += SizeOf(node.Left) + node.Values.Count;
                node = node.Right;
            }
            else node = node.Left;
        }
        return count;
    }

    // Values with key <= bound.
    private int CountAtMost(TKey bound)
    {
        var count = 0;
        var node = _root;
        while (node is not null)
        {
            if (node.Key.CompareTo(bound) <= 0)
            {
                count += SizeOf(node.Left) + node.Values.Count;
                node = node.Right;
            }
            else node = node.Left;
        }
        return count;
    }

    /// <summary>Every value in key order, oldest first. O(n).</summary>
    public IEnumerable<KeyValuePair<TKey, TValue>> InOrder()
    {
        // Iterative, with an explicit stack, so a large tree cannot overflow the call stack.
        var stack = new Stack<Node>();
        var node = _root;
        while (node is not null || stack.Count > 0)
        {
            while (node is not null)
            {
                stack.Push(node);
                node = node.Left;
            }
            node = stack.Pop();
            foreach (var value in node.Values) yield return new(node.Key, value);
            node = node.Right;
        }
    }

    public void Clear()
    {
        _root = null;
        NodeCount = 0;
    }

    // ------------------------------------------------------------------ balancing

    private static int HeightOf(Node? node) => node?.Height ?? 0;
    private static int SizeOf(Node? node) => node?.Size ?? 0;
    private static int BalanceOf(Node node) => HeightOf(node.Left) - HeightOf(node.Right);

    private static void Update(Node node)
    {
        node.Height = 1 + Math.Max(HeightOf(node.Left), HeightOf(node.Right));
        node.Size = node.Values.Count + SizeOf(node.Left) + SizeOf(node.Right);
    }

    // Restores the AVL rule at one node after a child subtree changed height. There are four
    // cases, named by where the extra height is:
    //   left-left   → rotate right
    //   right-right → rotate left
    //   left-right  → rotate the left child left, then this node right
    //   right-left  → rotate the right child right, then this node left
    private static Node Rebalance(Node node)
    {
        Update(node);
        var balance = BalanceOf(node);

        if (balance > 1)
        {
            if (BalanceOf(node.Left!) < 0) node.Left = RotateLeft(node.Left!);
            return RotateRight(node);
        }

        if (balance < -1)
        {
            if (BalanceOf(node.Right!) > 0) node.Right = RotateRight(node.Right!);
            return RotateLeft(node);
        }

        return node;
    }

    //        y              x
    //       / \            / \
    //      x   C   →      A   y
    //     / \                / \
    //    A   B              B   C
    private static Node RotateRight(Node y)
    {
        var x = y.Left!;
        y.Left = x.Right;
        x.Right = y;
        Update(y);
        Update(x);
        return x;
    }

    //      x                  y
    //     / \                / \
    //    A   y      →       x   C
    //       / \            / \
    //      B   C          A   B
    private static Node RotateLeft(Node x)
    {
        var y = x.Right!;
        x.Right = y.Left;
        y.Left = x;
        Update(x);
        Update(y);
        return y;
    }

    // ------------------------------------------------------------------ checks

    /// <summary>
    /// Walks the whole tree and throws if any invariant is broken: key order, the AVL balance
    /// rule, stored heights and sizes, and the node count. For tests; O(n).
    /// </summary>
    internal void CheckInvariants()
    {
        var nodes = 0;
        Check(_root, hasLow: false, low: default!, hasHigh: false, high: default!, ref nodes);
        if (nodes != NodeCount) throw new InvalidOperationException($"NodeCount is {NodeCount} but the tree has {nodes} nodes.");
    }

    private static (int Height, int Size) Check(Node? node, bool hasLow, TKey low, bool hasHigh, TKey high, ref int nodes)
    {
        if (node is null) return (0, 0);
        nodes++;

        if (hasLow && node.Key.CompareTo(low) <= 0) throw new InvalidOperationException($"Key {node.Key} is not above {low}.");
        if (hasHigh && node.Key.CompareTo(high) >= 0) throw new InvalidOperationException($"Key {node.Key} is not below {high}.");
        if (node.Values.Count == 0) throw new InvalidOperationException($"Key {node.Key} has no values.");

        var (lh, ls) = Check(node.Left, hasLow, low, true, node.Key, ref nodes);
        var (rh, rs) = Check(node.Right, true, node.Key, hasHigh, high, ref nodes);

        if (Math.Abs(lh - rh) > 1) throw new InvalidOperationException($"Node {node.Key} is out of balance ({lh} vs {rh}).");
        var height = 1 + Math.Max(lh, rh);
        var size = node.Values.Count + ls + rs;
        if (node.Height != height) throw new InvalidOperationException($"Node {node.Key} stores height {node.Height}, actual {height}.");
        if (node.Size != size) throw new InvalidOperationException($"Node {node.Key} stores size {node.Size}, actual {size}.");
        return (height, size);
    }
}
