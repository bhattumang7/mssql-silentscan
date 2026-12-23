using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine;

internal static class NAryJoinExpansion
{
    public static bool AddAlternatives(
        EngineMemo memo,
        IReadOnlyList<(RelOp Op, int GroupId)> inputs,
        IReadOnlyList<RelJoin> joins,
        int rootGroupId,
        CardinalityModelOptions ceOptions)
    {
        var predicates = joins.SelectMany(join => join.Predicates).ToList();
        var residuals = new List<ScalarOp>();
        foreach (var residual in joins.Select(join => join.ResidualPredicate).OfType<ScalarOp>())
        {
            ScalarOp.CollectConjuncts(residual, residuals);
        }

        if (predicates.Exists(predicate => predicate.IsNullSafeEqual) || residuals.Exists(residual => residual.UsedColRefs().IsEmpty))
        {
            return false;
        }

        var groups = inputs.Select(input => memo.GetGroup(input.GroupId)).ToList();
        var pool = new NAryJoinPredicatePool(predicates, residuals);
        var graph = new NAryJoinQueryGraph(
            [.. groups.Select(group => group.EstimatedRows)],
            BuildEdges(pool, predicates, residuals, groups));
        var sorted = graph.OriginalOrder();
        try
        {
            foreach (var order in graph.GenerateOrders().Where(order => !order.SequenceEqual(sorted)))
            {
                memo.AddJoinAlternative(rootGroupId, BuildChain(memo, ceOptions, pool, inputs, order));
            }
        }
        catch (UnmodeledEstimateException)
        {
            return false;
        }

        return true;
    }

    private static EngineGroupExpr BuildChain(
        EngineMemo memo,
        CardinalityModelOptions ceOptions,
        NAryJoinPredicatePool pool,
        IReadOnlyList<(RelOp Op, int GroupId)> inputs,
        int[] order)
    {
        var (currentOp, currentId) = inputs[order[0]];
        var currentCols = memo.GetGroup(currentId).Properties.OutputCols;
        var state = pool.NewPlacementState();
        for (var step = 1; ; step++)
        {
            var (nextOp, nextId) = inputs[order[step]];
            var nextCols = memo.GetGroup(nextId).Properties.OutputCols;
            var (predicates, residual) = pool.Place(currentCols, nextCols, state);
            var join = new RelJoin(currentOp, nextOp, JoinKind.Inner, predicates, residual);
            if (step == order.Length - 1)
            {
                return new EngineGroupExpr(join, EquatableList.Of(currentId, nextId));
            }

            currentId = memo.CreateOrGetJoinGroup(currentId, nextId, join, ceOptions);
            currentOp = join;
            currentCols = currentCols.Union(nextCols);
        }
    }

    private static List<int[]> BuildEdges(
        NAryJoinPredicatePool pool,
        List<JoinColPredicate> predicates,
        List<ScalarOp> residuals,
        List<EngineGroup> groups)
    {
        var columnSets = pool.EquivalenceClasses
            .Select(members => members.ToList())
            .Concat(predicates.Where(predicate => predicate.Operator != ComparisonOperator.Equal).Select(predicate => new List<ColRefId> { predicate.LeftCol, predicate.RightCol }))
            .Concat(residuals.Select(residual => residual.UsedColRefs().ToList()));
        var edges = new List<int[]>();
        foreach (var columns in columnSets.Where(columns => columns.Count > 1))
        {
            var nodes = columns.ConvertAll(column => groups.FindIndex(group => group.Properties.OutputCols.Contains(column)));
            if (nodes.TrueForAll(node => node >= 0))
            {
                edges.Add([.. nodes]);
            }
        }

        return edges;
    }
}
