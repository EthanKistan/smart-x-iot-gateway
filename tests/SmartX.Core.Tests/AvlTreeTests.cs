using SmartX.Core.Trees;

namespace SmartX.Core.Tests;

public class AvlTreeTests
{
    private static readonly DateTimeOffset T0 = new(2026, 11, 13, 0, 0, 0, TimeSpan.Zero);

    [Fact]
    public void Empty_tree_answers_every_query_with_nothing()
    {
        var tree = new AvlTree<int, string>();

        Assert.Equal(0, tree.Count);
        Assert.Equal(0, tree.Height);
        Assert.Empty(tree.RangeQuery(0, 100).Items);
        Assert.Equal(0, tree.CountInRange(0, 100));
        Assert.False(tree.TryGetMin(out _));
        Assert.False(tree.TryRemoveOldest(out _, out _));
        tree.CheckInvariants();
    }

    [Fact]
    public void Single_item_is_found_only_by_a_window_that_covers_it()
    {
        var tree = new AvlTree<int, string>();
        tree.Add(5, "five");

        Assert.Equal(["five"], tree.RangeQuery(5, 5).Items.Select(i => i.Value));
        Assert.Empty(tree.RangeQuery(6, 9).Items);
        Assert.Empty(tree.RangeQuery(0, 4).Items);
        Assert.Equal(1, tree.Height);
    }

    [Fact]
    public void Ascending_inserts_stay_balanced_instead_of_becoming_a_chain()
    {
        // Telemetry arrives in time order: the worst case for a plain BST, which would end up
        // 10,000 levels deep.
        var tree = new AvlTree<int, int>();
        for (var i = 0; i < 10_000; i++) tree.Add(i, i);

        tree.CheckInvariants();
        Assert.True(tree.Height <= 1.45 * Math.Log2(10_000) + 1, $"Height {tree.Height} is too tall.");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Random_inserts_and_deletes_keep_every_invariant(int seed)
    {
        var random = new Random(seed);
        var tree = new AvlTree<int, int>();
        var reference = new SortedDictionary<int, List<int>>();

        for (var step = 0; step < 5_000; step++)
        {
            var key = random.Next(0, 800);
            if (random.NextDouble() < 0.7)
            {
                tree.Add(key, step);
                if (!reference.TryGetValue(key, out var list)) reference[key] = list = [];
                list.Add(step);
            }
            else
            {
                Assert.Equal(reference.Remove(key), tree.Remove(key));
            }

            if (step % 250 == 0) tree.CheckInvariants();
        }

        tree.CheckInvariants();
        Assert.Equal(reference.Count, tree.NodeCount);
        Assert.Equal(reference.Values.Sum(v => v.Count), tree.Count);
        Assert.Equal(
            reference.SelectMany(p => p.Value.Select(v => (p.Key, v))),
            tree.InOrder().Select(p => (p.Key, p.Value)));
    }

    [Fact]
    public void Range_query_matches_a_brute_force_scan_and_returns_in_order()
    {
        var random = new Random(42);
        var tree = new AvlTree<DateTimeOffset, double>();
        var all = new List<(DateTimeOffset At, double Value)>();
        for (var i = 0; i < 3_000; i++)
        {
            var at = T0.AddSeconds(random.Next(0, 86_400));
            var value = random.NextDouble();
            tree.Add(at, value);
            all.Add((at, value));
        }

        for (var q = 0; q < 200; q++)
        {
            var from = T0.AddSeconds(random.Next(0, 86_400));
            var to = from.AddSeconds(random.Next(0, 20_000));

            var expected = all.Where(p => p.At >= from && p.At <= to).OrderBy(p => p.At).ToList();
            var actual = tree.RangeQuery(from, to).Items;

            Assert.Equal(expected.Count, actual.Count);
            Assert.Equal(expected.Select(p => p.At), actual.Select(p => p.Key));
            Assert.Equal(expected.Count, tree.CountInRange(from, to));
        }
    }

    [Fact]
    public void Range_query_visits_a_small_part_of_a_large_tree()
    {
        // One reading every 3 s for a day: 28,800 readings. Two hours of it is 2,400 readings.
        var tree = new AvlTree<DateTimeOffset, double>();
        for (var i = 0; i < 28_800; i++) tree.Add(T0.AddSeconds(i * 3), i);

        var result = tree.RangeQuery(T0.AddHours(14), T0.AddHours(16));

        Assert.Equal(2_401, result.Stats.Returned); // Both ends are inclusive.
        Assert.True(result.Stats.NodesVisited < result.Stats.Returned + 2 * tree.Height + 2,
            $"Visited {result.Stats.NodesVisited} nodes for {result.Stats.Returned} results.");
        Assert.True(result.Stats.NodesVisited < tree.Count / 10);
    }

    [Fact]
    public void Narrow_window_with_no_matches_costs_about_one_root_to_leaf_path()
    {
        var tree = new AvlTree<int, int>();
        for (var i = 0; i < 100_000; i += 2) tree.Add(i, i); // Even keys only.

        var result = tree.RangeQuery(5_001, 5_001); // An odd key: no match.

        Assert.Empty(result.Items);
        Assert.True(result.Stats.NodesVisited <= tree.Height, $"Visited {result.Stats.NodesVisited}, height {tree.Height}.");
    }

    [Fact]
    public void Equal_timestamps_are_all_kept_in_arrival_order()
    {
        var tree = new AvlTree<DateTimeOffset, double>();
        tree.Add(T0, 1);
        tree.Add(T0, 2);
        tree.Add(T0.AddSeconds(1), 3);
        tree.Add(T0, 4);

        Assert.Equal(4, tree.Count);
        Assert.Equal(2, tree.NodeCount);
        Assert.Equal([1d, 2, 4], tree.Find(T0));
        Assert.Equal([1d, 2, 4, 3], tree.RangeQuery(T0, T0.AddSeconds(1)).Items.Select(i => i.Value));
        Assert.Equal(3, tree.CountInRange(T0, T0));
    }

    [Fact]
    public void Reversed_or_out_of_range_windows_return_nothing()
    {
        var tree = new AvlTree<int, int>();
        for (var i = 10; i <= 20; i++) tree.Add(i, i);

        Assert.Empty(tree.RangeQuery(15, 12).Items);
        Assert.Equal(0, tree.CountInRange(15, 12));
        Assert.Empty(tree.RangeQuery(21, 99).Items);
        Assert.Empty(tree.RangeQuery(-5, 9).Items);
        Assert.Equal(11, tree.RangeQuery(-100, 100).Items.Count);
    }

    [Fact]
    public void Remove_oldest_trims_one_value_at_a_time_from_the_left()
    {
        var tree = new AvlTree<int, string>();
        tree.Add(2, "b");
        tree.Add(1, "a1");
        tree.Add(1, "a2");
        tree.Add(3, "c");

        Assert.True(tree.TryRemoveOldest(out var k1, out var v1));
        Assert.Equal((1, "a1"), (k1, v1));
        Assert.Equal(2, tree.Find(1).Count + tree.Find(2).Count);

        Assert.True(tree.TryRemoveOldest(out var k2, out var v2));
        Assert.Equal((1, "a2"), (k2, v2));
        Assert.Empty(tree.Find(1));

        tree.CheckInvariants();
        Assert.True(tree.TryGetMin(out var min));
        Assert.Equal(2, min);
    }

    [Fact]
    public void Trimming_to_a_capacity_keeps_the_newest_values_and_stays_balanced()
    {
        var tree = new AvlTree<int, int>();
        for (var i = 0; i < 5_000; i++)
        {
            tree.Add(i, i);
            while (tree.Count > 1_500) tree.TryRemoveOldest(out _, out _);
        }

        tree.CheckInvariants();
        Assert.Equal(1_500, tree.Count);
        Assert.True(tree.TryGetMin(out var min) && min == 3_500);
        Assert.True(tree.TryGetMax(out var max) && max == 4_999);
    }

    [Fact]
    public void Each_rotation_case_rebalances_three_keys()
    {
        // Left-left, right-right, left-right and right-left insert orders all end with the
        // middle key at the root and a height of 2.
        foreach (var order in new[] { new[] { 3, 2, 1 }, [1, 2, 3], [3, 1, 2], [1, 3, 2] })
        {
            var tree = new AvlTree<int, int>();
            foreach (var key in order) tree.Add(key, key);

            tree.CheckInvariants();
            Assert.Equal(2, tree.Height);
            Assert.Equal([1, 2, 3], tree.InOrder().Select(p => p.Key));
        }
    }
}
