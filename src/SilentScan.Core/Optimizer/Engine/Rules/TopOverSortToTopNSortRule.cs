using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class TopOverSortToTopNSortRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "TopOverSortToTopNSort";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStage Stages => EngineStage.TrivialPlan | EngineStage.AllSearch;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 18;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context)
    {
        if (expr.Op is not RelTop top || expr.ChildGroupIds.Count != 1)
        {
            return false;
        }

        if (top.WithTies || top.Percent.HasValue || (top.ConstantCount is not > 0 && !top.IsVariable))
        {
            return false;
        }

        var childGroup = context.Memo.GetGroup(expr.ChildGroupIds[0]);
        return childGroup.Expressions.Any(e => e.Op is RelSort);
    }

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var top = (RelTop)expr.Op;
        var childGroup = context.Memo.GetGroup(expr.ChildGroupIds[0]);
        var group = context.Group;
        var ctx = context.CostContext with { EffectiveDop = 1 };

        foreach (var sortExpr in childGroup.Expressions)
        {
            if (sortExpr.Op is not RelSort sort || sortExpr.ChildGroupIds.Count != 1)
            {
                continue;
            }

            var innerChildId = sortExpr.ChildGroupIds[0];
            var innerGroup = context.Memo.GetGroup(innerChildId);
            var childGoal = (top.ConstantCount ?? (long)Math.Max(1.0, group.EstimatedRows)) + (top.Offset ?? 0L);

            var innerOrderedPlan = context.OptimizeChild(
                innerChildId,
                new RequiredProperties(sort.OrderBy, Parallel: false, RowGoal: childGoal));
            if (innerOrderedPlan is not null
                && innerOrderedPlan.Node.Kind != PhysicalOperatorKind.Sort
                && RequiredProperties.OrderSatisfies(
                    innerOrderedPlan.DeliveredOrder,
                    sort.OrderBy,
                    innerOrderedPlan.EqualityBound,
                    innerGroup.Properties.EquivalenceClasses))
            {
                var topCost = OperatorCostModel.CostTop(innerOrderedPlan.Node.Cost, group.EstimatedRows, top.Offset ?? 0L, ctx);
                var topNode = new PhysicalPlanNode(
                    PhysicalOperatorKind.Top,
                    "Top",
                    group.EstimatedRows,
                    group.AverageRowBytes,
                    topCost,
                    [innerOrderedPlan.Node],
                    new PhysicalPlanMetadata(TopN: top.ConstantCount) { Offset = top.Offset })
                {
                    ActiveRowGoal = childGoal,
                };
                yield return EngineSubstitute.FromPhysical(
                    new DeliveredPlan(topNode, sort.OrderBy, innerOrderedPlan.EqualityBound, IsParallel: false, IsBatchMode: false));
            }

            var innerAnyPlan = context.OptimizeChild(
                innerChildId,
                new RequiredProperties(EquatableList<ColRefSortKey>.Empty, Parallel: false, RowGoal: 0.0));
            if (innerAnyPlan is not null)
            {
                var topNSortCost = OperatorCostModel.CostSort(
                    innerAnyPlan.Node.Cost,
                    innerGroup.EstimatedRows,
                    innerGroup.AverageRowBytes,
                    ctx,
                    new SortOptions(IsTopNSort: true, TopN: childGoal));
                var sortKeys = sort.OrderBy
                    .Select(k => new SortKey(context.Memo.ColRefs.Get(k.ColRef).BaseColumnName ?? context.Memo.ColRefs.Get(k.ColRef).DebugName, k.Descending))
                    .ToList();
                var topNSortNode = new PhysicalPlanNode(
                    PhysicalOperatorKind.Sort,
                    $"Sort (TopN {childGoal})",
                    group.EstimatedRows,
                    group.AverageRowBytes,
                    topNSortCost,
                    [innerAnyPlan.Node],
                    new PhysicalPlanMetadata(IsTopNSort: true, TopN: childGoal))
                {
                    ActiveRowGoal = childGoal,
                };
                yield return EngineSubstitute.FromPhysical(
                    new DeliveredPlan(topNSortNode, sort.OrderBy, innerAnyPlan.EqualityBound, IsParallel: false, IsBatchMode: false));
            }
        }
    }
}
