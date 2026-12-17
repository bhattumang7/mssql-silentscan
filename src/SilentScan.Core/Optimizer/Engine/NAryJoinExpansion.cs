using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine;

internal static class NAryJoinExpansion
{
    private const int MinimumInputs = 3;

    public static bool TryExpand(EngineMemo memo, RelJoin root, CardinalityModelOptions ceOptions, out int groupId)
    {
        groupId = -1;
        if (!TryFlatten(root, out var leaves, out var predicates, out var residuals))
        {
            return false;
        }

        var leafIds = leaves.Select(leaf => memo.InsertRelOp(leaf, ceOptions)).ToList();
        var leafGroups = leafIds.Select(memo.GetGroup).ToList();
        if (!AllPredicatesSpanInputs(predicates, residuals, leafGroups))
        {
            return false;
        }

        var pool = new NAryJoinPredicatePool(predicates, residuals);
        var sides = leaves.Select((leaf, index) => ToSide(memo, leaf, leafGroups[index])).ToList();
        var ranked = HeuristicJoinRanking.Order(sides, pool, memo.ColRefs, ceOptions);
        var rankedLeaves = ranked.Select(index => leaves[index]).ToList();
        var rankedIds = ranked.Select(index => leafIds[index]).ToList();
        var rankedGroups = ranked.Select(index => leafGroups[index]).ToList();

        var graph = new NAryJoinQueryGraph(
            [.. rankedGroups.Select(group => group.EstimatedRows)],
            BuildEdges(pool, rankedGroups));
        var orders = graph.GenerateOrders();

        var originalOrder = orders[^1];
        var alternatives = orders.Take(orders.Count - 1);
        BuildChain(memo, ceOptions, pool, rankedLeaves, rankedIds, rankedGroups, originalOrder, createRootGroup: true, out groupId);
        foreach (var order in alternatives)
        {
            var expr = BuildChain(memo, ceOptions, pool, rankedLeaves, rankedIds, rankedGroups, order, createRootGroup: false, out _);
            memo.AddJoinAlternative(groupId, expr);
        }

        return true;
    }

    private static EngineGroupExpr BuildChain(
        EngineMemo memo,
        CardinalityModelOptions ceOptions,
        NAryJoinPredicatePool pool,
        List<RelOp> leaves,
        List<int> ids,
        List<EngineGroup> groups,
        int[] order,
        bool createRootGroup,
        out int rootGroupId)
    {
        rootGroupId = -1;
        var currentOp = leaves[order[0]];
        var currentId = ids[order[0]];
        var currentCols = groups[order[0]].Properties.OutputCols;
        var state = pool.NewPlacementState();
        EngineGroupExpr? top = null;
        for (var step = 1; step < order.Length; step++)
        {
            var next = order[step];
            var (predicates, residual) = pool.Place(currentCols, groups[next].Properties.OutputCols, state);
            var join = new RelJoin(currentOp, leaves[next], JoinKind.Inner, predicates, residual);
            if (step < order.Length - 1)
            {
                currentId = memo.CreateOrGetJoinGroup(currentId, ids[next], join, ceOptions);
                currentOp = join;
                currentCols = currentCols.Union(groups[next].Properties.OutputCols);
                continue;
            }

            top = new EngineGroupExpr(join, EquatableList.Of(currentId, ids[next]));
            if (createRootGroup)
            {
                rootGroupId = memo.CreateOrGetJoinGroup(currentId, ids[next], join, ceOptions);
            }
        }

        return top!;
    }

    private static NAryJoinSide ToSide(EngineMemo memo, RelOp leaf, EngineGroup group)
    {
        var first = group.Expressions[0];
        var isSelect = first.Op is RelSelect && first.ChildGroupIds.Count == 1;
        var childRows = isSelect ? memo.GetGroup(first.ChildGroupIds[0]).EstimatedRows : 0.0;
        return new NAryJoinSide(leaf, group.Properties.OutputCols, group.Stats, group.EstimatedRows, group.TableCount, childRows, isSelect);
    }

    private static List<int[]> BuildEdges(NAryJoinPredicatePool pool, List<EngineGroup> groups)
    {
        var edges = new List<int[]>();
        foreach (var members in pool.EquivalenceClasses)
        {
            var nodes = new List<int>(members.Length);
            foreach (var member in members)
            {
                var node = groups.FindIndex(group => group.Properties.OutputCols.Contains(member));
                if (node < 0)
                {
                    nodes.Clear();
                    break;
                }

                nodes.Add(node);
            }

            if (nodes.Count > 1)
            {
                edges.Add([.. nodes]);
            }
        }

        return edges;
    }

    private static bool AllPredicatesSpanInputs(
        List<JoinColPredicate> predicates,
        List<ScalarOp> residuals,
        List<EngineGroup> groups)
    {
        bool Spans(ColRefSet used) =>
            !used.IsEmpty && groups.Count(group => group.Properties.OutputCols.Overlaps(used)) >= 2;

        return predicates.All(p => !p.IsNullSafeEqual && Spans(ColRefSet.From([p.LeftCol, p.RightCol])))
            && residuals.All(r => Spans(r.UsedColRefs()));
    }

    private static bool TryFlatten(
        RelJoin root,
        out List<RelOp> leaves,
        out List<JoinColPredicate> predicates,
        out List<ScalarOp> residuals)
    {
        leaves = [root];
        predicates = [];
        residuals = [];
        var index = 0;
        while (index < leaves.Count)
        {
            if (leaves[index] is RelJoin { Kind: JoinKind.Inner, IsApply: false, IsNullAware: false } join)
            {
                predicates.AddRange(join.Predicates);
                if (join.ResidualPredicate is not null)
                {
                    ScalarOp.CollectConjuncts(join.ResidualPredicate, residuals);
                }

                leaves[index] = join.Left;
                leaves.Add(join.Right);
                continue;
            }

            index++;
        }

        return leaves.Count >= MinimumInputs && leaves.All(leaf => leaf is not RelJoin);
    }
}
