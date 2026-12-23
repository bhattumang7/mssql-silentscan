using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;
using JoinHint = Microsoft.SqlServer.TransactSql.ScriptDom.JoinHint;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class AdaptiveJoinRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "AdaptiveJoin";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStages Stages => EngineStages.Search1 | EngineStages.Search2;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelJoin join ? JoinImplementationPromise.ForHash(join, expr, context) : 0;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context) =>
        expr.Op is RelJoin { Kind: JoinKind.Inner or JoinKind.LeftOuter, IsApply: false, Hint: JoinHint.None } join
        && expr.ChildGroupIds.Count == 2
        && JoinEquiKeyAvailability.HasKeys(join, context.Memo.GetGroup(expr.ChildGroupIds[0]), context.Memo.GetGroup(expr.ChildGroupIds[1]))
        && context.CeOptions.EffectiveCompatibilityLevel >= 140
        && (context.CostContext.BatchModeEnabled || context.CostContext.ColumnstoreBatchModeEnabled)
        && !context.ForceLoop
        && !context.ForceMerge
        && AdaptiveJoinThreshold.CostLinesVerified;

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

        if (EngineAccessHelper.HasColumnstoreAccess(leftGroup) || EngineAccessHelper.HasColumnstoreAccess(rightGroup))
        {
            yield break;
        }

        if (!context.CostContext.BatchModeEnabled
            || context.CeOptions.EffectiveCompatibilityLevel < 150
            || !BatchModeRowstoreJoinHeuristic.IsPromising(leftGroup, rightGroup, join, context.Memo.ColRefs)
            || !Costing.EngineOperatorCostVerifier.SupportsBatchModeTypes(
                context.Group.Properties.OutputCols,
                context.Memo.ColRefs,
                allowMaxStringOrBinaryLob: context.CeOptions.EffectiveCompatibilityLevel >= 170))
        {
            yield break;
        }

        if (FindSeekableProbeIndex(rightGroup, join.Predicates, context.Memo.ColRefs, context.CeOptions.EffectiveCompatibilityLevel) is not { } probeIndex)
        {
            yield break;
        }

        var group = context.Group;
        var parallel = context.RequiredProperties.Parallel && context.CostContext.EffectiveDop > 1;
        var ctx = parallel ? context.CostContext : context.CostContext with { EffectiveDop = 1 };

        var childReq = new RequiredProperties(EquatableList<ColRefSortKey>.Empty, parallel, PreferBatchMode: true);
        var buildPlan = context.OptimizeChild(leftId, context.JoinBitmaps(childReq, join.Kind, 0, leftId, rightId));
        var probePlan = context.OptimizeChild(rightId, context.JoinBitmaps(childReq, join.Kind, 1, rightId, leftId));
        if (buildPlan is null || probePlan is null)
        {
            yield break;
        }

        var eqCount = join.Predicates.Count(p => p.Operator == ComparisonOperator.Equal);
        var innerRowsPerExec = Math.Max(1.0, group.EstimatedRows / Math.Max(1.0, leftGroup.EstimatedRows));
        var probeTablePages = rightGroup.SingleTable is { } probeTable
            ? EngineAccessHelper.EstimateTablePages(probeTable, Math.Max(1.0, rightGroup.BaseRows))
            : Math.Max(1.0, rightGroup.BaseRows / 100.0);
        var singleProbeCost = OperatorCostModel.CostRangeScanOrSeek(
            innerRowsPerExec,
            Math.Max(1.0, rightGroup.BaseRows),
            Math.Max(1.0, Math.Ceiling(probeTablePages * 0.25)),
            isSeek: true,
            ctx);

        OperatorCost HashAt(double outer, double rowGoal = 0.0)
        {
            var output = AdaptiveJoinThreshold.ScaledOutput(group.EstimatedRows, leftGroup.EstimatedRows, outer);
            return OperatorCostModel.CostHashJoin(
                new JoinChildInput(buildPlan.Node.Cost, outer, leftGroup.AverageRowBytes),
                new JoinChildInput(probePlan.Node.Cost, rightGroup.EstimatedRows, rightGroup.AverageRowBytes),
                output,
                ctx,
                EngineAccessHelper.UnderRowGoal(
                    new HashJoinOptions(HashKeyColumns: Math.Max(1, eqCount), Kind: rowGoal > 0.0 ? join.Kind : JoinKind.Inner, BatchMode: true, PredicateUnits: HashJoinOptionsFactory.PredicateUnits(join)),
                    rightGroup.EstimatedRows,
                    output,
                    rowGoal));
        }

        var probePages = Math.Max(1.0, probeIndex.PageCount ?? 1.0);

        OperatorCost NestedLoopsAt(double outer)
        {
            var distinct = Math.Max(1.0, Math.Min(outer, rightGroup.EstimatedRows));
            var (rebindFactor, rewindFactor) = OperatorCostModel.ComputeCorrelatedIoFactors(outer, distinct, probePages, isOrdered: false, cachedPages: ctx.EstimatedPagesCached);
            return OperatorCostModel.CostNestedLoopsJoin(
                new JoinChildInput(buildPlan.Node.Cost, outer, leftGroup.AverageRowBytes),
                singleProbeCost,
                ctx,
                new NestedLoopsOptions(
                    IsCorrelated: true,
                    DistinctOuterKeys: distinct,
                    InnerRowsPerExecution: innerRowsPerExec,
                    InnerRebindIoFactor: rebindFactor,
                    InnerRewindIoFactor: rewindFactor));
        }

        var threshold = AdaptiveJoinThreshold.Solve(
            leftGroup.EstimatedRows,
            outer => HashAt(outer).SubtreeCost,
            outer => NestedLoopsAt(outer).SubtreeCost);
        var buildUpper = leftGroup.Properties.MaxCardinality is { } maxCardinality ? maxCardinality : AdaptiveJoinThreshold.CardMax;
        if (buildUpper <= AdaptiveJoinThreshold.CardOne
            || !AdaptiveJoinThreshold.IsValid(threshold, buildUpper, 0.0, context.RequiredProperties.RowGoal))
        {
            yield break;
        }

        var hashCost = HashAt(leftGroup.EstimatedRows, context.RequiredProperties.RowGoal);
        var nlCost = NestedLoopsAt(leftGroup.EstimatedRows);
        var chosenCost = leftGroup.EstimatedRows >= threshold ? hashCost : nlCost;
        var joinPreds = EngineCardinalityBridge.ToJoinPredicates(join.Predicates, context.Memo.ColRefs);
        var node = new PhysicalPlanNode(
            PhysicalOperatorKind.HashJoin,
            $"Adaptive Join ({join.Kind})",
            group.EstimatedRows,
            group.AverageRowBytes,
            chosenCost,
            [buildPlan.Node, probePlan.Node],
            new PhysicalPlanMetadata(JoinKind: join.Kind) { JoinPredicates = joinPreds, AdaptiveThresholdRows = threshold })
        {
            IsParallel = parallel,
            IsBatchMode = true,
            ActiveRowGoal = chosenCost.Lines is null ? 0.0 : context.RequiredProperties.RowGoal,
        };

        yield return EngineSubstitute.FromPhysical(
            new DeliveredPlan(node, EquatableList<ColRefSortKey>.Empty, ColRefSet.Empty, parallel, IsBatchMode: true));
    }

    private static CatalogIndex? FindSeekableProbeIndex(
        EngineGroup rightGroup,
        EquatableList<JoinColPredicate> predicates,
        ColRefTable colRefs,
        int compatibilityLevel)
    {
        if (rightGroup.SingleTable is not { } table)
        {
            return null;
        }

        var rightGet = EngineAccessHelper.FindBaseGet(rightGroup);
        if (rightGet?.TableHints?.ForceScan == true)
        {
            return null;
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

        return table.Indexes.FirstOrDefault(i =>
            !i.IsFiltered
            && EngineAccessHelper.IsBTreeIndex(i)
            && EngineAccessHelper.IsIndexAllowedByHints(i, rightGet?.TableHints)
            && i.KeyColumns.Count > 0
            && probeCols.Contains(i.KeyColumns[0]));
    }
}
