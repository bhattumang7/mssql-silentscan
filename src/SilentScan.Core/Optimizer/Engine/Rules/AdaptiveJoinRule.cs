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

    public EngineStages Stages => EngineStages.Search1 | EngineStages.Search2;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) => 11;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelJoin { Kind: JoinKind.Inner or JoinKind.LeftOuter, IsApply: false } join
        && expr.ChildGroupIds.Count == 2
        && join.Predicates.Any(p => p.Operator == ComparisonOperator.Equal)
        && context.CeOptions.EffectiveCompatibilityLevel >= 140
        && (context.CostContext.BatchModeEnabled || context.CostContext.ColumnstoreBatchModeEnabled)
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

        var hasColumnstore = EngineAccessHelper.HasColumnstoreAccess(leftGroup) || EngineAccessHelper.HasColumnstoreAccess(rightGroup);
        if (hasColumnstore)
        {
            if (!context.CostContext.ColumnstoreBatchModeEnabled)
            {
                yield break;
            }
        }
        else if (!context.CostContext.BatchModeEnabled
            || context.CeOptions.EffectiveCompatibilityLevel < 150
            || Math.Max(leftGroup.EstimatedRows, rightGroup.EstimatedRows) < CostConstants.BatchModeRowstoreThreshold
            || !Costing.EngineOperatorCostVerifier.SupportsBatchModeTypes(context.Group.Properties.OutputCols, context.Memo.ColRefs))
        {
            yield break;
        }

        if (!HasSeekableProbeIndex(rightGroup, join.Predicates, context.Memo.ColRefs, context.CeOptions.EffectiveCompatibilityLevel))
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

        var innerRowsPerExec = Math.Max(1.0, group.EstimatedRows / Math.Max(1.0, leftGroup.EstimatedRows));
        var distinctOuter = Math.Max(1.0, Math.Min(leftGroup.EstimatedRows, rightGroup.EstimatedRows));
        var probeTablePages = rightGroup.SingleTable is { } probeTable
            ? EngineAccessHelper.EstimateTablePages(probeTable, Math.Max(1.0, rightGroup.BaseRows))
            : Math.Max(1.0, rightGroup.BaseRows / 100.0);
        var singleProbeCost = OperatorCostModel.CostRangeScanOrSeek(
            innerRowsPerExec,
            Math.Max(1.0, rightGroup.BaseRows),
            Math.Max(1.0, Math.Ceiling(probeTablePages * 0.25)),
            isSeek: true,
            ctx);
        var nlCost = OperatorCostModel.CostNestedLoopsJoin(
            new JoinChildInput(buildPlan.Node.Cost, leftGroup.EstimatedRows, leftGroup.AverageRowBytes),
            singleProbeCost,
            ctx,
            new NestedLoopsOptions(
                IsCorrelated: true,
                DistinctOuterKeys: distinctOuter,
                InnerRowsPerExecution: innerRowsPerExec));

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

    private static bool HasSeekableProbeIndex(
        EngineGroup rightGroup,
        EquatableList<JoinColPredicate> predicates,
        ColRefTable colRefs,
        int compatibilityLevel)
    {
        if (rightGroup.SingleTable is not { } table)
        {
            return false;
        }

        var rightGet = EngineAccessHelper.FindBaseGet(rightGroup);
        if (rightGet?.TableHints?.ForceScan == true)
        {
            return false;
        }

        var probeCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in predicates)
        {
            if (p.Operator == ComparisonOperator.Equal
                && colRefs.Get(p.RightCol).BaseColumnName is { } name
                && EngineAccessHelper.CanJoinColumnsSeek(p.RightCol, p.LeftCol, colRefs, compatibilityLevel))
            {
                probeCols.Add(name);
            }
        }

        return table.Indexes.Any(i =>
            !i.IsFiltered
            && EngineAccessHelper.IsBTreeIndex(i)
            && EngineAccessHelper.IsIndexAllowedByHints(i, rightGet?.TableHints)
            && i.KeyColumns.Count > 0
            && probeCols.Contains(i.KeyColumns[0]));
    }
}
