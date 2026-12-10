using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class BitmapFilterPushdownRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "BitmapFilterPushdown";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStage Stages => EngineStage.Search1 | EngineStage.Search2;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 14;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelJoin { Kind: JoinKind.Inner or JoinKind.LeftSemi, IsApply: false } join
        && expr.ChildGroupIds.Count == 2
        && join.Predicates.Any(p => p.Operator == ComparisonOperator.Equal)
        && context.RequiredProperties.Parallel
        && context.CostContext.EffectiveDop > 1;

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var join = (RelJoin)expr.Op;
        var leftId = expr.ChildGroupIds[0];
        var rightId = expr.ChildGroupIds[1];
        var leftGroup = context.Memo.GetGroup(leftId);
        var rightGroup = context.Memo.GetGroup(rightId);

        if (rightGroup.EstimatedRows < leftGroup.EstimatedRows * 2.0 || rightGroup.EstimatedRows < 1000.0)
        {
            yield break;
        }

        var group = context.Group;
        var ctx = context.CostContext;

        var buildPlan = context.OptimizeChild(leftId, RequiredProperties.AnyParallel);
        var probePlan = context.OptimizeChild(rightId, RequiredProperties.AnyParallel);
        if (buildPlan is null || probePlan is null)
        {
            yield break;
        }

        var bitmapReduction = Math.Clamp(leftGroup.EstimatedRows / Math.Max(1.0, rightGroup.EstimatedRows), 0.05, 0.9);
        var filteredProbeRows = Math.Max(1.0, rightGroup.EstimatedRows * bitmapReduction);
        var eqCount = join.Predicates.Count(p => p.Operator == ComparisonOperator.Equal);

        var probeReducedCost = probePlan.Node.Cost with
        {
            CpuCost = probePlan.Node.Cost.CpuCost * bitmapReduction,
            SubtreeCost = probePlan.Node.Cost.EffectiveSubtreeIoCost + probePlan.Node.Cost.EffectiveSubtreeCpuCost * bitmapReduction,
        };

        var batchMode = ctx.BatchModeEnabled && rightGroup.EstimatedRows >= CostConstants.BatchModeRowstoreThreshold;
        var hashCost = OperatorCostModel.CostHashJoin(
            new JoinChildInput(buildPlan.Node.Cost, leftGroup.EstimatedRows, leftGroup.AverageRowBytes),
            new JoinChildInput(probeReducedCost, filteredProbeRows, rightGroup.AverageRowBytes),
            group.EstimatedRows,
            ctx,
            new HashJoinOptions(HashKeyColumns: Math.Max(1, eqCount), BatchMode: batchMode));

        var joinPreds = EngineCardinalityBridge.ToJoinPredicates(join.Predicates, context.Memo.ColRefs);
        var node = new PhysicalPlanNode(
            PhysicalOperatorKind.HashJoin,
            "Hash Match (Inner Join, Bitmap)",
            group.EstimatedRows,
            group.AverageRowBytes,
            hashCost,
            [buildPlan.Node, probePlan.Node],
            new PhysicalPlanMetadata(JoinKind: join.Kind) { JoinPredicates = joinPreds })
        {
            IsParallel = true,
            IsBatchMode = batchMode,
        };

        yield return EngineSubstitute.FromPhysical(
            new DeliveredPlan(node, EquatableList<ColRefSortKey>.Empty, ColRefSet.Empty, IsParallel: true, IsBatchMode: batchMode));
    }
}
