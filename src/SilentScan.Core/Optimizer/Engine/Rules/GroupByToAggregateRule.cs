using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class GroupByToAggregateRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "GroupByToAggregate";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStages Stages => EngineStages.TrivialPlan | EngineStages.AllSearch;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 10;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelGroupBy && expr.ChildGroupIds.Count == 1;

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

        if (!context.ForceHashGroup)
        {
            if (gb.GroupByCols.Count > 1)
            {
                var unreqChild = context.OptimizeChild(childId, new RequiredProperties(EquatableList<ColRefSortKey>.Empty, parallel));
                if (unreqChild is not null && IsOrderPermutationOfGroupBy(unreqChild.DeliveredOrder, gb.GroupByCols))
                {
                    var permOrder = EquatableList.From(unreqChild.DeliveredOrder.Take(gb.GroupByCols.Count).ToList());
                    var permCost = OperatorCostModel.CostStreamAggregate(
                        unreqChild.Node.Cost,
                        childGroup.EstimatedRows,
                        group.EstimatedRows,
                        gb.HasAggregateExpressions,
                        ctx);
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
                    };
                    yield return EngineSubstitute.FromPhysical(
                        new DeliveredPlan(permNode, permOrder, ColRefSet.Empty, parallel, IsBatchMode: false));
                }
            }

            var streamChild = gb.GroupByCols.Count > 0 || !parallel
                ? context.OptimizeChild(childId, new RequiredProperties(sortKeys, parallel))
                : null;
            if (streamChild is not null)
            {
                var streamCost = OperatorCostModel.CostStreamAggregate(
                    streamChild.Node.Cost,
                    childGroup.EstimatedRows,
                    group.EstimatedRows,
                    gb.HasAggregateExpressions,
                    ctx);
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
                };
                yield return EngineSubstitute.FromPhysical(
                    new DeliveredPlan(streamNode, sortKeys, ColRefSet.Empty, parallel, IsBatchMode: false));
            }
        }

        if (gb.GroupByCols.Count > 0 && !context.ForceOrderGroup)
        {
            var hashChild = context.OptimizeChild(childId, new RequiredProperties(EquatableList<ColRefSortKey>.Empty, parallel));
            if (hashChild is not null)
            {
                var batchMode = ctx.BatchModeEnabled
                    && childGroup.EstimatedRows >= CostConstants.BatchModeRowstoreThreshold
                    && Costing.EngineOperatorCostVerifier.SupportsBatchModeTypes(group.Properties.OutputCols, context.Memo.ColRefs)
                    && Costing.EngineOperatorCostVerifier.SupportsBatchModeTypes(childGroup.Properties.OutputCols, context.Memo.ColRefs);
                var hashOpts = new HashAggregateOptions(
                    GroupRowBytes: group.AverageRowBytes,
                    GroupKeyColumns: gb.GroupByCols.Count,
                    HasAggregateExpressions: gb.HasAggregateExpressions,
                    BatchMode: batchMode);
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
