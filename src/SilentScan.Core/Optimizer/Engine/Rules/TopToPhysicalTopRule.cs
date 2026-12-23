using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class TopToPhysicalTopRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "TopToPhysicalTop";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStages Stages => EngineStages.TrivialPlan | EngineStages.AllSearch;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => EngineImplementationPromise.Default;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelTop && expr.ChildGroupIds.Count == 1;

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var top = (RelTop)expr.Op;
        var childId = expr.ChildGroupIds[0];
        var group = context.Group;
        var ctx = context.CostContext with { EffectiveDop = 1 };

        var childGroup = context.Memo.GetGroup(childId);
        var rawGoal = group.EstimatedRows + (top.Offset ?? 0L);
        var childGoal = 0.0;
        if (!context.DisableRowGoal && childGroup.EstimatedRows > rawGoal)
        {
            childGoal = rawGoal > 0.0 && rawGoal < 1.0 ? 1.0 : rawGoal;
        }
        var childPlan = context.OptimizeChild(
            childId,
            context.ForInput(new RequiredProperties(context.RequiredProperties.RequiredOrder, Parallel: false, RowGoal: childGoal), PhysicalOperatorKind.Top, returnsOneRow: group.EstimatedRows <= 1.0 && top.ConstantCount is <= 1));
        if (childPlan is null)
        {
            yield break;
        }

        var topCost = OperatorCostModel.CostTop(childPlan.Node.Cost, group.EstimatedRows, top.Offset ?? 0L, ctx);
        if (childPlan.Node.Cost.Lines is { } childLines
            && TopCostModel.Cost(childLines, childPlan.Node.Cost, group.EstimatedRows, top.Offset ?? 0L, !childGroup.Properties.OuterRefs.IsEmpty) is { } withLines)
        {
            topCost = topCost with { Lines = withLines.Lines };
        }

        var node = new PhysicalPlanNode(
            PhysicalOperatorKind.Top,
            "Top",
            group.EstimatedRows,
            group.AverageRowBytes,
            topCost,
            [childPlan.Node],
            new PhysicalPlanMetadata(TopN: top.ConstantCount)
            {
                Offset = top.Offset,
                IsPercentTop = top.Percent.HasValue,
                IsVariableTop = top.IsVariable,
            })
        {
            ActiveRowGoal = childGoal,
        };

        yield return EngineSubstitute.FromPhysical(
            new DeliveredPlan(node, childPlan.DeliveredOrder, childPlan.EqualityBound, IsParallel: false, IsBatchMode: false));
    }
}
