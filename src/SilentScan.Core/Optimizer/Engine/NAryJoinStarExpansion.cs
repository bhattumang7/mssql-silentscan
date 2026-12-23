using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using JoinHint = Microsoft.SqlServer.TransactSql.ScriptDom.JoinHint;

namespace SilentScan.Core.Optimizer.Engine;

internal sealed record StarTraceFlags(bool Disabled, bool AnyFactSize, bool PlainFirstDimension, bool PlainDimensionOrder)
{
    public static StarTraceFlags From(IReadOnlySet<int> statement, IReadOnlySet<int>? global)
    {
        bool On(int flag) => statement.Contains(flag) || global?.Contains(flag) == true;

        return new StarTraceFlags(On(8797) || On(7498) || On(7495), On(9111), On(7491), On(9291) || On(9111));
    }
}

internal static class NAryJoinStarExpansion
{
    private const int MinimumInputs = 3;

    public static bool Expand(EngineMemo memo, RelOp root, CardinalityModelOptions ceOptions, StarTraceFlags flags)
    {
        if (flags.Disabled)
        {
            return false;
        }

        var added = false;
        var pending = new Stack<RelOp>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var op = pending.Pop();
            if (IsFlattenable(op))
            {
                var leaves = new List<RelOp>();
                var predicates = new List<JoinColPredicate>();
                var residuals = new List<ScalarOp>();
                Flatten(op, leaves, predicates, residuals);
                foreach (var leaf in leaves)
                {
                    pending.Push(leaf);
                }

                if (leaves.Count >= MinimumInputs && leaves.TrueForAll(leaf => leaf is not RelJoin))
                {
                    added |= TryExpandTree(new Tree(memo, ceOptions, (RelJoin)op, leaves, new NAryJoinPredicatePool(predicates, residuals)), flags);
                }

                continue;
            }

            foreach (var child in Children(op))
            {
                pending.Push(child);
            }
        }

        return added;
    }

    public static bool HasNAryCluster(RelOp root)
    {
        var pending = new Stack<RelOp>();
        pending.Push(root);
        while (pending.Count > 0)
        {
            var op = pending.Pop();
            var inputs = new List<RelOp>();
            if (IsFlattenable(op))
            {
                Flatten(op, inputs, [], []);
                if (inputs.Count >= MinimumInputs)
                {
                    return true;
                }
            }
            else
            {
                inputs.AddRange(Children(op));
            }

            foreach (var input in inputs)
            {
                pending.Push(input);
            }
        }

        return false;
    }

    private static bool IsFlattenable(RelOp op) =>
        op is RelJoin { Kind: JoinKind.Inner, IsApply: false, IsNullAware: false, Hint: JoinHint.None };

    private static IEnumerable<RelOp> Children(RelOp op) => op switch
    {
        RelSelect select => [select.Child],
        RelProject project => [project.Child],
        RelSort sort => [sort.Child],
        RelTop top => [top.Child],
        RelGroupBy groupBy => [groupBy.Child],
        RelSequenceProject sequence => [sequence.Child],
        RelSpool spool => [spool.Child],
        RelUnionAll union => [union.Left, union.Right],
        RelJoin join => [join.Left, join.Right],
        _ => [],
    };

    private static void Flatten(RelOp op, List<RelOp> leaves, List<JoinColPredicate> predicates, List<ScalarOp> residuals)
    {
        if (!IsFlattenable(op))
        {
            leaves.Add(op);
            return;
        }

        var join = (RelJoin)op;
        Flatten(join.Left, leaves, predicates, residuals);
        Flatten(join.Right, leaves, predicates, residuals);
        predicates.AddRange(join.Predicates);
        if (join.ResidualPredicate is not null)
        {
            ScalarOp.CollectConjuncts(join.ResidualPredicate, residuals);
        }
    }

    private static bool TryExpandTree(Tree tree, StarTraceFlags flags)
    {
        try
        {
            return ExpandTree(tree, flags);
        }
        catch (Cardinality.UnmodeledEstimateException)
        {
            return false;
        }
    }

    private static bool ExpandTree(Tree tree, StarTraceFlags flags)
    {
        var pages = tree.Groups
            .Select(group => group.SingleTable is { } table ? Rules.EngineAccessHelper.EstimateTablePages(table, group.BaseRows) : (double?)null)
            .ToList();
        var fact = NAryJoinSnowflake.ChooseFact(pages, flags.AnyFactSize);
        if (fact < 0 || tree.Leaves[fact] is not (RelGet or RelSelect { Child: RelGet }))
        {
            return false;
        }

        var info = NAryJoinSnowflake.Build(
            tree.Leaves.Count,
            fact,
            (from, to) => tree.Connected(from, to),
            (from, to) => tree.Estimate(SnowflakeNode.Join(SnowflakeNode.Leaf(from), SnowflakeNode.Leaf(to))).Group.EstimatedRows,
            table => tree.Groups[table].EstimatedRows);

        var dimensions = new List<Dimension>();
        foreach (var branch in info.Branches)
        {
            if (tree.Groups[branch.FirstTable].EstimatedRows > tree.Groups[fact].EstimatedRows)
            {
                continue;
            }

            var keys = tree.KeyComparisons(tree.Columns(fact), tree.Columns(branch.Tables));
            if (keys.Count == 1)
            {
                dimensions.Add(new Dimension(branch, keys[0]));
            }
        }

        for (var count = 1; count <= dimensions.Count; count++)
        {
            var used = dimensions.Take(count).ToList();
            AddAlternative(tree, fact, used, []);
            AddJoinedWithoutBitmap(tree, fact, used, flags);
        }

        if (dimensions.Count > 0 && flags.PlainDimensionOrder)
        {
            AddAlternative(tree, fact, dimensions, [.. Enumerable.Range(0, dimensions.Count)]);
        }

        return dimensions.Count > 0;
    }

    private static void AddJoinedWithoutBitmap(Tree tree, int fact, List<Dimension> used, StarTraceFlags flags)
    {
        if (used.Count < 2 || tree.Groups[fact].SingleTable is not { } table)
        {
            return;
        }

        var clustered = table.Indexes.FirstOrDefault(index =>
            index.IsClustered && Rules.EngineAccessHelper.IsBTreeIndex(index) && index.KeyColumns.Count > 0);
        var clusteredDimension = clustered is null ? -1 : used.FindIndex(dimension => IsKey(tree, dimension, clustered));
        if (flags.PlainFirstDimension
            && clusteredDimension != 0
            && table.Indexes.Any(index => Rules.EngineAccessHelper.IsBTreeIndex(index) && index.KeyColumns.Count > 0 && IsKey(tree, used[0], index)))
        {
            AddAlternative(tree, fact, used, [0]);
        }

        if (clustered is not null)
        {
            AddAlternative(tree, fact, used, [Math.Max(0, clusteredDimension)]);
        }
    }

    private static bool IsKey(Tree tree, Dimension dimension, CatalogIndex index) =>
        string.Equals(tree.Memo.ColRefs.Get(dimension.FactKey).BaseColumnName, index.KeyColumns[0], StringComparison.OrdinalIgnoreCase);

    private static void AddAlternative(Tree tree, int fact, List<Dimension> used, HashSet<int> plain)
    {
        var probed = Enumerable.Range(0, used.Count).Where(index => !plain.Contains(index)).ToList();
        var factGroup = tree.Groups[fact];
        var currentOp = tree.Leaves[fact];
        var currentId = tree.LeafIds[fact];
        var currentColumns = tree.Columns(fact);
        if (probed.Count > 0)
        {
            var filter = new RelProbeFilter(
                currentOp,
                currentOp is RelSelect select ? select.Predicate : null,
                EquatableList.From(probed.Select(index => new BitmapProbe(used[index].FactKey, tree.Materialize(used[index].Branch.Tree).Id))));
            var rows = Math.Max(1.0, probed.Aggregate(factGroup.EstimatedRows, (value, index) => value * used[index].Branch.Selectivity));
            currentId = tree.Memo.InsertProbeFilter(filter, currentId, rows);
        }

        var covered = new SortedSet<int> { fact };
        foreach (var dimension in used)
        {
            covered.UnionWith(dimension.Branch.Tables);
        }

        var remaining = new SortedSet<int>(Enumerable.Range(0, tree.Leaves.Count).Where(table => !covered.Contains(table)));
        var state = tree.Pool.NewPlacementState();
        var cumulativeOp = currentOp;
        var cumulative = factGroup;
        var order = plain.Order().Concat(probed).ToList();
        EngineGroupExpr? top = null;
        for (var step = 0; step < order.Count; step++)
        {
            var index = order[step];
            var dimension = used[index];
            var (branchId, branchOp) = tree.Materialize(dimension.Branch.Tree);
            var branchColumns = tree.Columns(dimension.Branch.Tables);
            var (predicates, residual) = tree.Pool.Place(branchColumns, currentColumns, state);
            var join = new RelJoin(branchOp, currentOp, JoinKind.Inner, predicates, residual);
            cumulative = tree.Memo.EstimateJoinGroup(
                tree.Memo.GetGroup(branchId),
                cumulative,
                new RelJoin(branchOp, cumulativeOp, JoinKind.Inner, predicates, residual),
                tree.CeOptions);
            cumulativeOp = new RelJoin(branchOp, cumulativeOp, JoinKind.Inner, predicates, residual);
            currentColumns = currentColumns.Union(branchColumns);
            RelOp op = plain.Contains(index) ? join : new RelBitmapJoin(join);
            var last = step == order.Count - 1 && remaining.Count == 0;
            if (last)
            {
                top = new EngineGroupExpr(op, EquatableList.Of(branchId, currentId));
            }
            else
            {
                var pendingSelectivity = order.Skip(step + 1)
                    .Where(probed.Contains)
                    .Aggregate(1.0, (value, later) => value * used[later].Branch.Selectivity);
                currentId = tree.Memo.InsertStarJoin(op, branchId, currentId, cumulative, cumulative.EstimatedRows * pendingSelectivity);
                currentOp = join;
            }
        }

        while (remaining.Count > 0)
        {
            var next = tree.NextTable(covered, remaining);
            remaining.Remove(next);
            covered.Add(next);
            var (predicates, residual) = tree.Pool.Place(currentColumns, tree.Columns(next), state);
            var join = new RelJoin(currentOp, tree.Leaves[next], JoinKind.Inner, predicates, residual);
            currentColumns = currentColumns.Union(tree.Columns(next));
            if (remaining.Count == 0)
            {
                top = new EngineGroupExpr(join, EquatableList.Of(currentId, tree.LeafIds[next]));
            }
            else
            {
                currentId = tree.Memo.CreateOrGetJoinGroup(currentId, tree.LeafIds[next], join, tree.CeOptions);
                currentOp = join;
            }
        }

        tree.Memo.AddJoinAlternative(tree.RootId, top!);
    }

    private sealed record Dimension(SnowflakeBranch Branch, ColRefId FactKey);

    private sealed class Tree
    {
        private readonly Dictionary<SnowflakeNode, (RelOp Op, EngineGroup Group)> _estimates = [];

        public Tree(EngineMemo memo, CardinalityModelOptions ceOptions, RelJoin root, List<RelOp> leaves, NAryJoinPredicatePool pool)
        {
            Memo = memo;
            CeOptions = ceOptions;
            Leaves = leaves;
            Pool = pool;
            RootId = memo.InsertRelOp(root, ceOptions);
            LeafIds = leaves.ConvertAll(leaf => memo.InsertRelOp(leaf, ceOptions));
            Groups = LeafIds.ConvertAll(memo.GetGroup);
        }

        public EngineMemo Memo { get; }

        public CardinalityModelOptions CeOptions { get; }

        public List<RelOp> Leaves { get; }

        public NAryJoinPredicatePool Pool { get; }

        public int RootId { get; }

        public List<int> LeafIds { get; }

        public List<EngineGroup> Groups { get; }

        public ColRefSet Columns(int table) => Groups[table].Properties.OutputCols;

        public ColRefSet Columns(IReadOnlyList<int> tables) =>
            tables.Aggregate(ColRefSet.Empty, (columns, table) => columns.Union(Columns(table)));

        public bool Connected(int from, int to)
        {
            var (predicates, residual) = Pool.Place(Columns(from), Columns(to), Pool.NewPlacementState());
            return predicates.Count > 0 || residual is not null;
        }

        public List<ColRefId> KeyComparisons(ColRefSet fact, ColRefSet branch) =>
            Pool.Place(fact, branch, Pool.NewPlacementState()).Predicates
                .Where(predicate => predicate.Operator == ComparisonOperator.Equal)
                .Select(predicate => predicate.LeftCol)
                .ToList();

        public int NextTable(SortedSet<int> covered, SortedSet<int> remaining)
        {
            var connected = remaining.Where(table => covered.Any(other => Connected(other, table))).ToList();
            return connected.Count == 0 ? remaining.Min : connected.MinBy(table => Groups[table].EstimatedRows);
        }

        public (RelOp Op, EngineGroup Group) Estimate(SnowflakeNode node)
        {
            if (node.Left is null || node.Right is null)
            {
                return (Leaves[node.Table], Groups[node.Table]);
            }

            if (_estimates.TryGetValue(node, out var known))
            {
                return known;
            }

            var left = Estimate(node.Left);
            var right = Estimate(node.Right);
            var join = Join(left.Op, left.Group, right.Op, right.Group);
            var estimate = (Op: (RelOp)join, Group: Memo.EstimateJoinGroup(left.Group, right.Group, join, CeOptions));
            _estimates[node] = estimate;
            return estimate;
        }

        public (int Id, RelOp Op) Materialize(SnowflakeNode node)
        {
            if (node.Left is null || node.Right is null)
            {
                return (LeafIds[node.Table], Leaves[node.Table]);
            }

            var (leftId, leftOp) = Materialize(node.Left);
            var (rightId, rightOp) = Materialize(node.Right);
            var join = Join(leftOp, Memo.GetGroup(leftId), rightOp, Memo.GetGroup(rightId));
            return (Memo.CreateOrGetJoinGroup(leftId, rightId, join, CeOptions), join);
        }

        private RelJoin Join(RelOp left, EngineGroup leftGroup, RelOp right, EngineGroup rightGroup)
        {
            var (predicates, residual) = Pool.Place(leftGroup.Properties.OutputCols, rightGroup.Properties.OutputCols, Pool.NewPlacementState());
            return new RelJoin(left, right, JoinKind.Inner, predicates, residual);
        }
    }
}
