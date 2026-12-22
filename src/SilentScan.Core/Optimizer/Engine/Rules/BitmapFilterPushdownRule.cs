using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class BitmapFilterPushdownRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "BitmapFilterPushdown";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStages Stages => EngineStages.Search1 | EngineStages.Search2;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 14;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelJoin { Kind: JoinKind.Inner or JoinKind.LeftSemi, IsApply: false } join
        && expr.ChildGroupIds.Count == 2
        && JoinEquiKeyAvailability.HasKeys(join, context.Memo.GetGroup(expr.ChildGroupIds[0]), context.Memo.GetGroup(expr.ChildGroupIds[1]))
        && !context.ForceLoop
        && !context.ForceMerge
        && ((context.RequiredProperties.Parallel && context.CostContext.EffectiveDop > 1)
            || ((context.CostContext.BatchModeEnabled || context.CostContext.ColumnstoreBatchModeEnabled) && context.CeOptions.EffectiveCompatibilityLevel >= 130));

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

        var parallel = context.RequiredProperties.Parallel && context.CostContext.EffectiveDop > 1;
        var hasCs = EngineAccessHelper.HasColumnstoreAccess(rightGroup);
        var batchMode = (hasCs && context.CostContext.ColumnstoreBatchModeEnabled)
            || (!hasCs && context.CostContext.BatchModeEnabled && BatchModeRowstoreJoinHeuristic.IsPromising(leftGroup, rightGroup, join, context.Memo.ColRefs));

        if (!parallel && !batchMode)
        {
            yield break;
        }

        var eqPreds = join.Predicates.Where(p => p.Operator == ComparisonOperator.Equal).ToList();
        if (!batchMode && (eqPreds.Count != 1
            || !IsRowModeBitmapEligibleType(context.Memo.ColRefs.Get(eqPreds[0].LeftCol).Type)
            || !IsRowModeBitmapEligibleType(context.Memo.ColRefs.Get(eqPreds[0].RightCol).Type)))
        {
            yield break;
        }

        if (!IsProbeBitmapPushable(rightGroup))
        {
            yield break;
        }

        var group = context.Group;
        var ctx = parallel ? context.CostContext : context.CostContext with { EffectiveDop = 1 };
        var buildReq = new RequiredProperties(EquatableList<ColRefSortKey>.Empty, parallel, PreferBatchMode: batchMode);
        var probeRowGoal = EngineAccessHelper.ResolveHashJoinProbeRowGoal(join.Kind, rightGroup.EstimatedRows, group.EstimatedRows, context.RequiredProperties.RowGoal);
        var probeReq = new RequiredProperties(EquatableList<ColRefSortKey>.Empty, parallel, probeRowGoal, PreferBatchMode: batchMode);

        var buildPlan = context.OptimizeChild(leftId, buildReq);
        var probePlan = context.OptimizeChild(rightId, probeReq);
        if (buildPlan is null || probePlan is null)
        {
            yield break;
        }

        var buildDistinct = EstimateBuildDistinct(leftGroup, eqPreds[0].LeftCol);
        var probeDistinct = EstimateBuildDistinct(rightGroup, eqPreds[0].RightCol);
        var bitmapReduction = Math.Clamp(buildDistinct / Math.Max(1.0, probeDistinct), 0.02, 0.95);
        var filteredProbeRows = Math.Max(1.0, rightGroup.EstimatedRows * bitmapReduction);

        var probeReducedCost = probePlan.Node.Cost with
        {
            CpuCost = probePlan.Node.Cost.CpuCost * bitmapReduction,
            SubtreeCost = probePlan.Node.Cost.EffectiveSubtreeIoCost + probePlan.Node.Cost.EffectiveSubtreeCpuCost * bitmapReduction,
        };

        var hashCost = OperatorCostModel.CostHashJoin(
            new JoinChildInput(buildPlan.Node.Cost, leftGroup.EstimatedRows, leftGroup.AverageRowBytes),
            new JoinChildInput(probeReducedCost, filteredProbeRows, rightGroup.AverageRowBytes),
            group.EstimatedRows,
            ctx,
            new HashJoinOptions(HashKeyColumns: Math.Max(1, eqPreds.Count), BatchMode: batchMode));

        var joinPreds = EngineCardinalityBridge.ToJoinPredicates(join.Predicates, context.Memo.ColRefs);
        var node = new PhysicalPlanNode(
            PhysicalOperatorKind.HashJoin,
            $"Hash Match ({join.Kind}, Bitmap)",
            group.EstimatedRows,
            group.AverageRowBytes,
            hashCost,
            [buildPlan.Node, probePlan.Node],
            new PhysicalPlanMetadata(JoinKind: join.Kind) { JoinPredicates = joinPreds })
        {
            IsParallel = parallel,
            IsBatchMode = batchMode,
        };

        yield return EngineSubstitute.FromPhysical(
            new DeliveredPlan(node, EquatableList<ColRefSortKey>.Empty, ColRefSet.Empty, parallel, IsBatchMode: batchMode));
    }

    private static bool IsRowModeBitmapEligibleType(SqlType? type) => type?.Category is
        SqlTypeCategory.TinyInt
        or SqlTypeCategory.SmallInt
        or SqlTypeCategory.Int
        or SqlTypeCategory.BigInt
        or SqlTypeCategory.Date
        or SqlTypeCategory.DateTime
        or SqlTypeCategory.SmallDateTime
        or SqlTypeCategory.DateTime2
        or SqlTypeCategory.Money
        or SqlTypeCategory.SmallMoney;

    private static bool IsProbeBitmapPushable(EngineGroup rightGroup)
    {
        return rightGroup.Expressions.Any(e => e.Op is RelGet or RelSelect);
    }

    private static double EstimateBuildDistinct(EngineGroup group, ColRefId colRef)
    {
        if (group.Stats.ColumnStats.TryGetValue(colRef, out var colStats) && colStats.DistinctCount > 0.0)
        {
            return colStats.DistinctCount;
        }

        return Math.Max(1.0, group.EstimatedRows);
    }
}
