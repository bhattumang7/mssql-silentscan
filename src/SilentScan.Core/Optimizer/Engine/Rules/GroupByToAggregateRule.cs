using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public enum GroupByAlgorithm
{
    Stream,
    Hash,
    DistinctSort,
}

public sealed class GroupByToAggregateRule(GroupByAlgorithm algorithm) : IEngineRule
{
    public int RuleId { get; set; }

    public GroupByAlgorithm Algorithm => algorithm;

    public string Name => "GroupByToAggregate";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStages Stages => EngineStages.TrivialPlan | EngineStages.AllSearch;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => algorithm switch
    {
        GroupByAlgorithm.Stream => EngineImplementationPromise.ForStreamAggregate(expr, context),
        GroupByAlgorithm.Hash => EngineImplementationPromise.ForHashAggregate(expr, context),
        _ => EngineImplementationPromise.ForDistinctSort(expr, context),
    };

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelGroupBy && expr.ChildGroupIds.Count == 1 && !UnionArms.DistinctOverConcatDisabled(expr, context.Memo);

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var gb = (RelGroupBy)expr.Op;
        var childId = expr.ChildGroupIds[0];
        var childGroup = context.Memo.GetGroup(childId);
        var group = context.Group;
        var parallel = context.RequiredProperties.Parallel && context.CostContext.EffectiveDop > 1;
        var ctx = parallel ? context.CostContext : context.CostContext with { EffectiveDop = 1 };

        var gbColNames = gb.GroupByCols
            .Select(c => context.Memo.ColRefs.Get(c).BaseColumnName ?? context.Memo.ColRefs.Get(c).DebugName)
            .ToList();
        var sortKeys = EquatableList.From(gb.GroupByCols.Select(c => new ColRefSortKey(c)));

        var childContext = LoopJoinChildContext.Rebind(
            context.RequiredProperties.Context, !childGroup.Properties.OuterRefs.IsEmpty);
        var streamRowGoal = StreamAggregateChildRowGoal(context.RequiredProperties.RowGoal, childGroup.EstimatedRows, group.EstimatedRows);
        if (algorithm == GroupByAlgorithm.Stream && (!context.ForceHashGroup || gb.GroupByCols.Count == 0))
        {
            if (gb.GroupByCols.Count > 1 && !parallel)
            {
                var unreqChild = context.OptimizeChild(childId, context.PassBitmaps(context.ForInput(new RequiredProperties(EquatableList<ColRefSortKey>.Empty, parallel, RowGoal: streamRowGoal, Context: childContext), PhysicalOperatorKind.StreamAggregate)));
                if (unreqChild is not null && IsOrderPermutationOfGroupBy(unreqChild.DeliveredOrder, gb.GroupByCols))
                {
                    var permOrder = EquatableList.From(unreqChild.DeliveredOrder.Take(gb.GroupByCols.Count).ToList());
                    var permCost = OperatorCostModel.CostStreamAggregate(
                        unreqChild.Node.Cost,
                        childGroup.EstimatedRows,
                        group.EstimatedRows,
                        gb.HasAggregateExpressions,
                        ctx,
                        context.RequiredProperties.RowGoal,
                        !childGroup.Properties.OuterRefs.IsEmpty);
                    var permNode = new PhysicalPlanNode(
                        PhysicalOperatorKind.StreamAggregate,
                        $"Stream Aggregate ({string.Join(", ", gbColNames)})",
                        group.EstimatedRows,
                        group.AverageRowBytes,
                        permCost,
                        [unreqChild.Node],
                        new PhysicalPlanMetadata(HasAggregateExpressions: gb.HasAggregateExpressions) { GroupByColumns = gbColNames })
                    {
                        IsParallel = parallel,
                        ActiveRowGoal = context.RequiredProperties.RowGoal,
                    };
                    yield return EngineSubstitute.FromPhysical(
                        new DeliveredPlan(permNode, permOrder, ColRefSet.Empty, parallel, IsBatchMode: false));
                }
            }

            var streamChild = gb.GroupByCols.Count > 0 || !parallel
                ? OptimizePartitionedChild(context, expr, context.PassBitmaps(context.ForInput(new RequiredProperties(sortKeys, parallel, RowGoal: streamRowGoal, Context: childContext), PhysicalOperatorKind.StreamAggregate)))
                : null;
            if (streamChild is not null)
            {
                var streamCost = OperatorCostModel.CostStreamAggregate(
                    streamChild.Node.Cost,
                    childGroup.EstimatedRows,
                    group.EstimatedRows,
                    gb.HasAggregateExpressions,
                    ctx,
                    context.RequiredProperties.RowGoal,
                    !childGroup.Properties.OuterRefs.IsEmpty);
                var streamNode = new PhysicalPlanNode(
                    PhysicalOperatorKind.StreamAggregate,
                    $"Stream Aggregate ({string.Join(", ", gbColNames)})",
                    group.EstimatedRows,
                    group.AverageRowBytes,
                    streamCost,
                    [streamChild.Node],
                    new PhysicalPlanMetadata(HasAggregateExpressions: gb.HasAggregateExpressions) { GroupByColumns = gbColNames })
                {
                    IsParallel = parallel,
                    ActiveRowGoal = context.RequiredProperties.RowGoal,
                };
                yield return EngineSubstitute.FromPhysical(
                    new DeliveredPlan(streamNode, sortKeys, ColRefSet.Empty, parallel, IsBatchMode: false));
            }
        }

        if (algorithm == GroupByAlgorithm.DistinctSort
            && !context.ForceHashGroup
            && !gb.HasAggregateExpressions
            && !gb.HasGroupingSets
            && gb.GroupByCols.Count > 0
            && !childGroup.Properties.HasUniqueKey(ColRefSet.From(gb.GroupByCols)))
        {
            var sortChild = OptimizePartitionedChild(context, expr, context.PassBitmaps(context.ForInput(new RequiredProperties(EquatableList<ColRefSortKey>.Empty, parallel, Context: childContext), PhysicalOperatorKind.Sort)));
            if (sortChild is not null)
            {
                var sortCost = OperatorCostModel.CostSort(
                    sortChild.Node.Cost,
                    childGroup.EstimatedRows,
                    group.AverageRowBytes,
                    ctx,
                    new SortOptions(ChildHasUnboundParameters: !childGroup.Properties.OuterRefs.IsEmpty, OutputRows: group.EstimatedRows));
                var sortNode = new PhysicalPlanNode(
                    PhysicalOperatorKind.Sort,
                    "Sort (Distinct Sort)",
                    group.EstimatedRows,
                    group.AverageRowBytes,
                    sortCost,
                    [sortChild.Node],
                    new PhysicalPlanMetadata { IsDistinctSort = true })
                {
                    IsParallel = parallel,
                };
                yield return EngineSubstitute.FromPhysical(
                    new DeliveredPlan(sortNode, sortKeys, ColRefSet.Empty, parallel, IsBatchMode: false));
            }
        }

        if (algorithm == GroupByAlgorithm.Hash && gb.GroupByCols.Count > 0 && !context.ForceOrderGroup)
        {
            var flowDistinctGoal = !gb.HasAggregateExpressions
                ? FlowDistinctChildRowGoal(context.RequiredProperties.RowGoal, childGroup.EstimatedRows, group.EstimatedRows)
                : 0.0;
            var batchMode = ctx.BatchModeEnabled
                && childGroup.EstimatedRows >= CostConstants.BatchModeRowstoreThreshold
                && !gb.HasMinMaxOverStringOrBinary
                && (gb.Aggregates is null || gb.Aggregates.All(aggregate => aggregate.SupportsBatch))
                && Costing.EngineOperatorCostVerifier.SupportsBatchModeTypes(group.Properties.OutputCols, context.Memo.ColRefs)
                && Costing.EngineOperatorCostVerifier.SupportsBatchModeTypes(childGroup.Properties.OutputCols, context.Memo.ColRefs);
            var hashRequired = context.PassBitmaps(context.ForInput(new RequiredProperties(EquatableList<ColRefSortKey>.Empty, parallel, RowGoal: flowDistinctGoal, Context: childContext), PhysicalOperatorKind.HashAggregate));
            var hashChild = batchMode
                ? context.OptimizeChild(childId, hashRequired)
                : OptimizePartitionedChild(context, expr, hashRequired);
            if (hashChild is not null)
            {
                var hashOpts = HashAggregateOptionsFactory.Create(gb, childGroup, group, context, batchMode, gb.Aggregates) with
                {
                    RowGoal = context.RequiredProperties.RowGoal,
                    FlowDistinct = !gb.HasAggregateExpressions,
                    ChildHasUnboundParameters = !childGroup.Properties.OuterRefs.IsEmpty,
                };
                var hashCost = OperatorCostModel.CostHashAggregate(
                    hashChild.Node.Cost,
                    childGroup.EstimatedRows,
                    group.EstimatedRows,
                    ctx,
                    hashOpts);
                var hashNode = new PhysicalPlanNode(
                    PhysicalOperatorKind.HashAggregate,
                    $"Hash Match (Aggregate {string.Join(", ", gbColNames)})",
                    group.EstimatedRows,
                    group.AverageRowBytes,
                    hashCost,
                    [hashChild.Node],
                    new PhysicalPlanMetadata(HasAggregateExpressions: gb.HasAggregateExpressions) { GroupByColumns = gbColNames })
                {
                    IsParallel = parallel,
                    IsBatchMode = batchMode,
                };
                yield return EngineSubstitute.FromPhysical(
                    new DeliveredPlan(hashNode, EquatableList<ColRefSortKey>.Empty, ColRefSet.Empty, parallel, batchMode));
            }
        }
    }

    private static DeliveredPlan? OptimizePartitionedChild(EngineRuleContext context, EngineGroupExpr expr, RequiredProperties required)
    {
        var groupByCols = ((RelGroupBy)expr.Op).GroupByCols;
        var childId = expr.ChildGroupIds[0];
        if (!required.Parallel || groupByCols.Count == 0)
        {
            return context.OptimizeChild(childId, required);
        }

        var input = context.OptimizeChild(childId, RequiredProperties.AnyParallel with { RowGoal = required.RowGoal, Context = required.Context, Bitmaps = required.Bitmaps });
        if (input is null || ParallelJoinExchangeRule.KeyRowBytes(groupByCols, context.Memo.ColRefs) is not { } keyBytes)
        {
            return null;
        }

        var childGroup = context.Memo.GetGroup(childId);
        var node = ParallelJoinExchangeRule.Repartition(input.Node, childGroup, groupByCols.Count, keyBytes, context);
        return EnginePropertyEnforcer.Enforce(
            input with { Node = node, DeliveredOrder = EquatableList<ColRefSortKey>.Empty, IsParallel = true },
            required,
            childGroup.Properties.EquivalenceClasses,
            context.Memo.ColRefs,
            context.CostContext,
            childGroup.Properties.OutputCols.Count,
            !childGroup.Properties.OuterRefs.IsEmpty,
            childGroup.Properties.MaxCardinality);
    }

    private static double StreamAggregateChildRowGoal(double parentGoal, double childRows, double outputRows)
    {
        if (parentGoal <= 0.0 || childRows <= 0.0)
        {
            return 0.0;
        }

        var effectiveOut = Math.Min(childRows, outputRows);
        var scale = effectiveOut >= 1.0 ? childRows / effectiveOut : childRows;
        var childGoal = parentGoal * scale;
        return childRows <= childGoal ? 0.0 : childGoal;
    }

    private static double FlowDistinctChildRowGoal(double parentGoal, double childRows, double outputRows)
    {
        var effectiveOut = Math.Min(childRows, outputRows);
        if (parentGoal <= 0.0 || childRows <= 0.0 || effectiveOut <= 0.0 || childRows < effectiveOut)
        {
            return 0.0;
        }

        if (Math.Abs(parentGoal - 1.0) < 1e-12)
        {
            return 1.0;
        }

        var bMinus1 = Math.Max(0.0, effectiveOut - 1.0);
        var aMinus1 = Math.Max(0.0, childRows - 1.0);
        double childGoal;
        if (bMinus1 >= 1.0 && aMinus1 >= 1.0)
        {
            var gMinus1 = Math.Max(0.0, parentGoal - 1.0);
            childGoal = 1.0 + (aMinus1 / bMinus1) * gMinus1;
        }
        else
        {
            childGoal = parentGoal;
        }

        return childRows <= childGoal ? 0.0 : childGoal;
    }

    private static bool IsOrderPermutationOfGroupBy(
        EquatableList<ColRefSortKey> deliveredOrder,
        EquatableList<ColRefId> groupByCols)
    {
        if (deliveredOrder.Count < groupByCols.Count)
        {
            return false;
        }

        var gbSet = ColRefSet.From(groupByCols);
        var seen = ColRefSet.Empty;
        for (var i = 0; i < groupByCols.Count; i++)
        {
            var col = deliveredOrder[i].ColRef;
            if (!gbSet.Contains(col) || seen.Contains(col))
            {
                return false;
            }

            seen = seen.Add(col);
        }

        return seen.Count == groupByCols.Count;
    }
}
