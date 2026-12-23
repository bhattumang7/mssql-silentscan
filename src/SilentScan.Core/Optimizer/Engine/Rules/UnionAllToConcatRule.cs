using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class UnionAllToConcatRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "UnionAllToConcat";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStages Stages => EngineStages.AllSearch;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 10;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelUnionAll && expr.ChildGroupIds.Count == 2;

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var union = (RelUnionAll)expr.Op;
        var parallel = context.RequiredProperties.Parallel && context.CostContext.EffectiveDop > 1;
        var rowGoal = context.RequiredProperties.RowGoal;
        var group = context.Group;
        var batchMode = context.CostContext.BatchModeEnabled
            && group.EstimatedRows >= CostConstants.BatchModeRowstoreThreshold
            && Costing.EngineOperatorCostVerifier.SupportsBatchModeTypes(group.Properties.OutputCols, context.Memo.ColRefs);

        var childReq = context.PassBitmaps(new RequiredProperties(EquatableList<ColRefSortKey>.Empty, parallel, rowGoal, batchMode));
        var leftPlan = context.OptimizeChild(expr.ChildGroupIds[0], childReq);
        var rightPlan = context.OptimizeChild(expr.ChildGroupIds[1], childReq);
        if (leftPlan is not null && rightPlan is not null)
        {
            var isBatch = batchMode && (leftPlan.IsBatchMode || rightPlan.IsBatchMode);
            var combinedCost = EngineAccessHelper.CombineConcatCosts([leftPlan.Node, rightPlan.Node], isMergeConcat: false, group.EstimatedRows, parallel ? context.CostContext.EffectiveDop : 1);
            var node = new PhysicalPlanNode(
                PhysicalOperatorKind.Concatenation,
                "Concatenation",
                group.EstimatedRows,
                group.AverageRowBytes,
                combinedCost,
                [leftPlan.Node, rightPlan.Node],
                new PhysicalPlanMetadata())
            {
                IsParallel = parallel,
                IsBatchMode = isBatch,
            };

            yield return EngineSubstitute.FromPhysical(
                new DeliveredPlan(node, EquatableList<ColRefSortKey>.Empty, ColRefSet.Empty, parallel, isBatch));
        }

        if (context.RequiredProperties.RequiredOrder.Count > 0
            && TryMapRequiredOrder(union, context.RequiredProperties.RequiredOrder, group.Properties.EquivalenceClasses, out var leftOrder, out var rightOrder))
        {
            var leftOrderedPlan = context.OptimizeChild(expr.ChildGroupIds[0], new RequiredProperties(leftOrder, parallel, rowGoal));
            var rightOrderedPlan = context.OptimizeChild(expr.ChildGroupIds[1], new RequiredProperties(rightOrder, parallel, rowGoal));
            if (leftOrderedPlan is not null && rightOrderedPlan is not null)
            {
                var mergeCost = EngineAccessHelper.CombineConcatCosts([leftOrderedPlan.Node, rightOrderedPlan.Node], isMergeConcat: true, group.EstimatedRows, parallel ? context.CostContext.EffectiveDop : 1);
                var mergeNode = new PhysicalPlanNode(
                    PhysicalOperatorKind.Concatenation,
                    "Concatenation (Merge)",
                    group.EstimatedRows,
                    group.AverageRowBytes,
                    mergeCost,
                    [leftOrderedPlan.Node, rightOrderedPlan.Node],
                    new PhysicalPlanMetadata())
                {
                    IsParallel = parallel,
                };

                yield return EngineSubstitute.FromPhysical(
                    new DeliveredPlan(mergeNode, context.RequiredProperties.RequiredOrder, ColRefSet.Empty, parallel, IsBatchMode: false));
            }
        }
    }

    private static bool TryMapRequiredOrder(
        RelUnionAll union,
        EquatableList<ColRefSortKey> requiredOrder,
        ColRefEquivalenceClasses eqClasses,
        out EquatableList<ColRefSortKey> leftOrder,
        out EquatableList<ColRefSortKey> rightOrder)
    {
        var leftKeys = new List<ColRefSortKey>(requiredOrder.Count);
        var rightKeys = new List<ColRefSortKey>(requiredOrder.Count);
        foreach (var rk in requiredOrder)
        {
            UnionColumnMap? match = null;
            foreach (var m in union.ColumnMappings)
            {
                if (m.OutputCol == rk.ColRef || eqClasses.AreEquivalent(m.OutputCol, rk.ColRef))
                {
                    match = m;
                    break;
                }
            }

            if (match is null)
            {
                leftOrder = EquatableList<ColRefSortKey>.Empty;
                rightOrder = EquatableList<ColRefSortKey>.Empty;
                return false;
            }

            leftKeys.Add(new ColRefSortKey(match.LeftCol, rk.Descending));
            rightKeys.Add(new ColRefSortKey(match.RightCol, rk.Descending));
        }

        leftOrder = EquatableList.From(leftKeys);
        rightOrder = EquatableList.From(rightKeys);
        return true;
    }
}
