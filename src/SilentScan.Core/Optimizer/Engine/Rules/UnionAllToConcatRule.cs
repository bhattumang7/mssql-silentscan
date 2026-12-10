using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class UnionAllToConcatRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "UnionAllToConcat";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStage Stages => EngineStage.AllSearch;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 10;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelUnionAll && expr.ChildGroupIds.Count == 2;

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var parallel = context.RequiredProperties.Parallel && context.CostContext.EffectiveDop > 1;
        var childReq = new RequiredProperties(EquatableList<ColRefSortKey>.Empty, parallel);
        var leftPlan = context.OptimizeChild(expr.ChildGroupIds[0], childReq);
        var rightPlan = context.OptimizeChild(expr.ChildGroupIds[1], childReq);
        if (leftPlan is null || rightPlan is null)
        {
            yield break;
        }

        var group = context.Group;
        var combinedCost = new OperatorCost(
            0.0,
            CostConstants.ComputeScalarCpuPerRow,
            leftPlan.Node.Cost.SubtreeCost + rightPlan.Node.Cost.SubtreeCost + CostConstants.ComputeScalarCpuPerRow,
            Math.Max(leftPlan.Node.Cost.MemoryGrantKb, rightPlan.Node.Cost.MemoryGrantKb),
            leftPlan.Node.Cost.SpillIoCost + rightPlan.Node.Cost.SpillIoCost,
            0.0,
            leftPlan.Node.Cost.EffectiveSubtreeIoCost + rightPlan.Node.Cost.EffectiveSubtreeIoCost);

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
        };

        yield return EngineSubstitute.FromPhysical(
            new DeliveredPlan(node, EquatableList<ColRefSortKey>.Empty, ColRefSet.Empty, parallel, IsBatchMode: false));
    }
}
