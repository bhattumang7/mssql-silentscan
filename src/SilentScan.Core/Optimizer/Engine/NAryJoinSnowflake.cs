namespace SilentScan.Core.Optimizer.Engine;

internal sealed record SnowflakeNode(int Table, SnowflakeNode? Left, SnowflakeNode? Right)
{
    public static SnowflakeNode Leaf(int table) => new(table, null, null);

    public static SnowflakeNode Join(SnowflakeNode left, SnowflakeNode right) => new(-1, left, right);
}

internal sealed record SnowflakeBranch(int FirstTable, double Selectivity, SnowflakeNode Tree, IReadOnlyList<int> Tables);

internal sealed record SnowflakeInfo(int Fact, IReadOnlyList<SnowflakeBranch> Branches);

internal static class NAryJoinSnowflake
{
    public const double MinimumFactPages = 100.0;

    private sealed class Edge(int from, int to, int depth, Edge? parent, double selectivity)
    {
        public int From { get; } = from;

        public int To { get; } = to;

        public int Depth { get; } = depth;

        public Edge? Parent { get; } = parent;

        public double Selectivity { get; } = selectivity;
    }

    private sealed class Subtree(SnowflakeNode tree, Edge edge, double selectivity, List<int> tables)
    {
        public SnowflakeNode Tree { get; set; } = tree;

        public Edge Edge { get; set; } = edge;

        public double Selectivity { get; set; } = selectivity;

        public List<int> Tables { get; } = tables;
    }

    public static int ChooseFact(IReadOnlyList<double?> pages, bool anySize)
    {
        var fact = -1;
        var largest = 0.0;
        for (var node = 0; node < pages.Count; node++)
        {
            if (pages[node] is { } count && count > largest)
            {
                largest = count;
                fact = node;
            }
        }

        return largest >= MinimumFactPages || anySize ? fact : -1;
    }

    public static SnowflakeInfo Build(
        int tableCount,
        int fact,
        Func<int, int, bool> connected,
        Func<int, int, double> joinRows,
        Func<int, double> rows)
    {
        var edges = SpanningTree(tableCount, fact, connected, joinRows, rows);
        var subtrees = Reduce(edges);
        var branches = subtrees
            .Select(subtree => new SnowflakeBranch(subtree.Edge.To, subtree.Selectivity, subtree.Tree, subtree.Tables))
            .ToList();
        SortBySelectivity(branches);
        return new SnowflakeInfo(fact, branches);
    }

    private static List<Edge> SpanningTree(
        int tableCount,
        int fact,
        Func<int, int, bool> connected,
        Func<int, int, double> joinRows,
        Func<int, double> rows)
    {
        var edges = new List<Edge> { new(-1, fact, 0, null, 1.0) };
        var visited = new HashSet<int> { fact };
        for (var next = 0; next < edges.Count; next++)
        {
            var from = edges[next].To;
            for (var to = 0; to < tableCount; to++)
            {
                if (visited.Contains(to) || !connected(from, to))
                {
                    continue;
                }

                visited.Add(to);
                var parentRows = rows(from);
                var selectivity = parentRows <= 0.0 ? 1.0 : Clamp(joinRows(from, to) / parentRows);
                edges.Add(new Edge(from, to, edges[next].Depth + 1, edges[next], selectivity));
            }
        }

        return edges;
    }

    private static List<Subtree> Reduce(List<Edge> edges)
    {
        var subtrees = new List<Subtree>();
        if (edges.Count < 2)
        {
            return subtrees;
        }

        var level = edges[^1].Depth;
        for (var index = edges.Count - 1; index >= 1; index--)
        {
            var edge = edges[index];
            if (edge.Depth < level)
            {
                ReduceLevel(subtrees);
                level = edge.Depth;
            }

            if (!subtrees.Exists(subtree => ReferenceEquals(subtree.Edge, edge)))
            {
                subtrees.Add(new Subtree(SnowflakeNode.Leaf(edge.To), edge, edge.Selectivity, [edge.To]));
            }
        }

        return subtrees;
    }

    private static void ReduceLevel(List<Subtree> subtrees)
    {
        for (var index = 0; index < subtrees.Count; index++)
        {
            var subtree = subtrees[index];
            var parent = subtree.Edge.Parent!;
            subtree.Tree = SnowflakeNode.Join(subtree.Tree, SnowflakeNode.Leaf(subtree.Edge.From));
            subtree.Tables.Add(subtree.Edge.From);
            subtree.Edge = parent;
            subtree.Selectivity = Clamp(parent.Selectivity * subtree.Selectivity);

            var other = index + 1;
            while (other < subtrees.Count)
            {
                var sibling = subtrees[other];
                if (!ReferenceEquals(sibling.Edge.Parent, parent))
                {
                    other++;
                    continue;
                }

                subtree.Tree = SnowflakeNode.Join(sibling.Tree, subtree.Tree);
                subtree.Tables.AddRange(sibling.Tables);
                subtree.Selectivity = Clamp(sibling.Selectivity * subtree.Selectivity);
                subtrees[other] = subtrees[^1];
                subtrees.RemoveAt(subtrees.Count - 1);
            }
        }
    }

    private static void SortBySelectivity(List<SnowflakeBranch> branches)
    {
        for (var first = 0; first < branches.Count - 1; first++)
        {
            var smallest = first;
            for (var next = first + 1; next < branches.Count; next++)
            {
                if (branches[next].Selectivity < branches[smallest].Selectivity)
                {
                    smallest = next;
                }
            }

            (branches[first], branches[smallest]) = (branches[smallest], branches[first]);
        }
    }

    private static double Clamp(double selectivity)
    {
        if (double.IsNaN(selectivity) || selectivity > 1.0)
        {
            return 1.0;
        }

        return selectivity < 0.0 ? 0.0 : selectivity;
    }
}
