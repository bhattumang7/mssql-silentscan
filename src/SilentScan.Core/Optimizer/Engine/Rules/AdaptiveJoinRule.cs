using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class AdaptiveJoinRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "AdaptiveJoin";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStage Stages => EngineStage.Search1 | EngineStage.Search2;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 11;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelJoin { Kind: JoinKind.Inner or JoinKind.LeftOuter, IsApply: false } join
        && expr.ChildGroupIds.Count == 2
        && join.Predicates.Any(p => p.Operator == ComparisonOperator.Equal)
        && context.CeOptions.EffectiveCompatibilityLevel >= 140
        && context.CostContext.BatchModeEnabled
        && !context.ForceLoop
        && !context.ForceMerge;

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var join = (RelJoin)expr.Op;
        var leftId = expr.ChildGroupIds[0];
        var rightId = expr.ChildGroupIds[1];
        var leftGroup = context.Memo.GetGroup(leftId);
        var rightGroup = context.Memo.GetGroup(rightId);

        if (leftGroup.EstimatedRows < 1.0 || rightGroup.EstimatedRows < 1.0)
        {
            yield break;
        }

        var hasColumnstore = HasColumnstoreAccess(leftGroup) || HasColumnstoreAccess(rightGroup);
        if (!hasColumnstore && Math.Max(leftGroup.EstimatedRows, rightGroup.EstimatedRows) < CostConstants.BatchModeRowstoreThreshold)
        {
            yield break;
        }

        if (!HasSeekableProbeIndex(rightGroup, join.Predicates, context.Memo.ColRefs))
        {
            yield break;
        }

        var group = context.Group;
        var parallel = context.RequiredProperties.Parallel && context.CostContext.EffectiveDop > 1;
        var ctx = parallel ? context.CostContext : context.CostContext with { EffectiveDop = 1 };

        var childReq = new RequiredProperties(EquatableList<ColRefSortKey>.Empty, parallel, PreferBatchMode: true);
        var buildPlan = context.OptimizeChild(leftId, childReq);
        var probePlan = context.OptimizeChild(rightId, childReq);
        if (buildPlan is null || probePlan is null)
        {
            yield break;
        }

        var eqCount = join.Predicates.Count(p => p.Operator == ComparisonOperator.Equal);
        var hashCost = OperatorCostModel.CostHashJoin(
            new JoinChildInput(buildPlan.Node.Cost, leftGroup.EstimatedRows, leftGroup.AverageRowBytes),
            new JoinChildInput(probePlan.Node.Cost, rightGroup.EstimatedRows, rightGroup.AverageRowBytes),
            group.EstimatedRows,
            ctx,
            new HashJoinOptions(HashKeyColumns: Math.Max(1, eqCount), BatchMode: true));

        var nlCost = OperatorCostModel.CostNestedLoopsJoin(
            new JoinChildInput(buildPlan.Node.Cost, leftGroup.EstimatedRows, leftGroup.AverageRowBytes),
            probePlan.Node.Cost,
            ctx);

        var chosenCost = hashCost.SubtreeCost <= nlCost.SubtreeCost ? hashCost : nlCost;
        var joinPreds = EngineCardinalityBridge.ToJoinPredicates(join.Predicates, context.Memo.ColRefs);
        var node = new PhysicalPlanNode(
            PhysicalOperatorKind.HashJoin,
            $"Adaptive Join ({join.Kind})",
            group.EstimatedRows,
            group.AverageRowBytes,
            chosenCost,
            [buildPlan.Node, probePlan.Node],
            new PhysicalPlanMetadata(JoinKind: join.Kind) { JoinPredicates = joinPreds })
        {
            IsParallel = parallel,
            IsBatchMode = true,
        };

        yield return EngineSubstitute.FromPhysical(
            new DeliveredPlan(node, EquatableList<ColRefSortKey>.Empty, ColRefSet.Empty, parallel, IsBatchMode: true));
    }

    private static bool HasColumnstoreAccess(EngineGroup group) =>
        group.SingleTable is { Indexes: { } idxs } && idxs.Any(i => i.IsColumnstore && !i.IsDisabled);

    private static bool HasSeekableProbeIndex(
        EngineGroup rightGroup,
        EquatableList<JoinColPredicate> predicates,
        ColRefTable colRefs)
    {
        if (rightGroup.SingleTable is not { } table)
        {
            return false;
        }

        var probeColNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in predicates)
        {
            if (p.Operator == ComparisonOperator.Equal && colRefs.Get(p.RightCol).BaseColumnName is { } name)
            {
                probeColNames.Add(name);
            }
        }

        return table.Indexes.Any(i =>
            EngineAccessHelper.IsBTreeIndex(i)
            && i.KeyColumns.Count > 0
            && probeColNames.Contains(i.KeyColumns[0]));
    }
}
