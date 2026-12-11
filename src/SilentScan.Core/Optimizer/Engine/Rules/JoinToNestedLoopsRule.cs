using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class JoinToNestedLoopsRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "JoinToNestedLoops";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStage Stages => EngineStage.AllSearch;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) =>
        context.ForceLoop ? 30 : 12;

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context)
    {
        if (expr.Op is not RelJoin join || expr.ChildGroupIds.Count != 2)
        {
            return false;
        }

        if (context.ForceHash || context.ForceMerge)
        {
            if (!context.ForceLoop)
            {
                return false;
            }
        }

        return join.Kind is JoinKind.Inner or JoinKind.LeftOuter or JoinKind.LeftSemi or JoinKind.LeftAntiSemi;
    }

    public IEnumerable<EngineSubstitute> Apply(EngineGroupExpr expr, EngineRuleContext context)
    {
        var join = (RelJoin)expr.Op;
        var leftId = expr.ChildGroupIds[0];
        var rightId = expr.ChildGroupIds[1];
        var leftGroup = context.Memo.GetGroup(leftId);
        var rightGroup = context.Memo.GetGroup(rightId);
        var group = context.Group;
        var parallel = context.RequiredProperties.Parallel && context.CostContext.EffectiveDop > 1;
        var ctx = parallel ? context.CostContext : context.CostContext with { EffectiveDop = 1 };

        var rowGoal = context.RequiredProperties.RowGoal;
        var effectiveOuterRows = rowGoal > 0.0 && rowGoal < leftGroup.EstimatedRows
            ? Math.Max(1.0, rowGoal)
            : leftGroup.EstimatedRows;

        var canPushOrderToOuter = context.RequiredProperties.RequiredOrder.Count > 0
            && context.RequiredProperties.RequiredOrder.All(k => leftGroup.Properties.OutputCols.Contains(k.ColRef));
        var outerOrderReq = canPushOrderToOuter
            ? context.RequiredProperties.RequiredOrder
            : EquatableList<ColRefSortKey>.Empty;
        var outerReq = new RequiredProperties(outerOrderReq, parallel, rowGoal);
        var outerPlan = context.OptimizeChild(leftId, outerReq);
        if (outerPlan is null)
        {
            yield break;
        }

        var innerRowsPerExec = Math.Max(1.0, group.EstimatedRows / Math.Max(1.0, leftGroup.EstimatedRows));
        var distinctOuter = Math.Max(1.0, Math.Min(effectiveOuterRows, rightGroup.EstimatedRows));

        foreach (var indexSeekInner in TryBuildCorrelatedIndexSeekInner(join, rightGroup, outerPlan, effectiveOuterRows, distinctOuter, innerRowsPerExec, ctx, context.Memo.ColRefs))
        {
            var seekPages = Math.Max(1.0, indexSeekInner.Details.Index?.PageCount ?? indexSeekInner.Details.Table?.DataPageCount ?? 1.0);
            var (rebindFactor, rewindFactor) = OperatorCostModel.ComputeCorrelatedIoFactors(
                effectiveOuterRows,
                distinctOuter,
                seekPages,
                isOrdered: false,
                cachedPages: ctx.EstimatedPagesCached);
            double? totalInnerIoOverride = null;
            if (indexSeekInner.Kind == PhysicalOperatorKind.KeyLookup && indexSeekInner.Children.Count > 0)
            {
                var safeDistinct = Math.Clamp(distinctOuter, 1.0, effectiveOuterRows);
                var rebinds = Math.Max(0.0, safeDistinct - 1.0);
                var rewinds = Math.Max(0.0, effectiveOuterRows - safeDistinct);
                var seekSingleIo = indexSeekInner.Children[0].Cost.EffectiveSubtreeIoCost;
                var seekTotalIo = seekSingleIo
                    + rebinds * seekSingleIo * Math.Clamp(rebindFactor, 0.0, 1.0)
                    + rewinds * seekSingleIo * Math.Clamp(rewindFactor, 0.0, 1.0);
                var tablePages = Math.Max(1.0, rightGroup.SingleTable?.DataPageCount ?? rightGroup.BaseRows / 20.0);
                var totalLookups = Math.Max(1.0, effectiveOuterRows * innerRowsPerExec);
                var distinctLookups = Math.Clamp(safeDistinct * innerRowsPerExec, 1.0, totalLookups);
                var lookupPhysIos = OperatorCostModel.ComputePhysicalIOs(
                    totalLookups, distinctLookups, tablePages, ctx.EstimatedPagesCached, isOrdered: false);
                totalInnerIoOverride = seekTotalIo + lookupPhysIos * CostConstants.RandomReadIo;
            }

            var nlOpts = new NestedLoopsOptions(
                IsCorrelated: true,
                DistinctOuterKeys: distinctOuter,
                InnerRowsPerExecution: innerRowsPerExec,
                InnerRebindIoFactor: rebindFactor,
                InnerRewindIoFactor: rewindFactor,
                TotalInnerIoOverride: totalInnerIoOverride);

            var nlCost = OperatorCostModel.CostNestedLoopsJoin(
                new JoinChildInput(outerPlan.Node.Cost, effectiveOuterRows, leftGroup.AverageRowBytes),
                indexSeekInner.Cost,
                ctx,
                nlOpts);

            var joinPreds = EngineCardinalityBridge.ToJoinPredicates(join.Predicates, context.Memo.ColRefs);
            var nlNode = new PhysicalPlanNode(
                PhysicalOperatorKind.NestedLoopsJoin,
                $"Nested Loops ({join.Kind})",
                group.EstimatedRows,
                group.AverageRowBytes,
                nlCost,
                [outerPlan.Node, indexSeekInner],
                new PhysicalPlanMetadata(JoinKind: join.Kind) { JoinPredicates = joinPreds })
            {
                IsParallel = parallel,
            };

            yield return EngineSubstitute.FromPhysical(
                new DeliveredPlan(nlNode, outerPlan.DeliveredOrder, outerPlan.EqualityBound, parallel, IsBatchMode: false));
        }

        var innerPlan = context.OptimizeChild(rightId, RequiredProperties.AnySerial);
        if (innerPlan is not null)
        {
            var nlOpts = new NestedLoopsOptions(
                IsCorrelated: join.IsApply || join.Predicates.Count > 0,
                DistinctOuterKeys: distinctOuter,
                InnerRowsPerExecution: innerRowsPerExec);

            var cost = OperatorCostModel.CostNestedLoopsJoin(
                new JoinChildInput(outerPlan.Node.Cost, effectiveOuterRows, leftGroup.AverageRowBytes),
                innerPlan.Node.Cost,
                ctx,
                nlOpts);

            var joinPreds = EngineCardinalityBridge.ToJoinPredicates(join.Predicates, context.Memo.ColRefs);
            var nlNode = new PhysicalPlanNode(
                PhysicalOperatorKind.NestedLoopsJoin,
                $"Nested Loops ({join.Kind})",
                group.EstimatedRows,
                group.AverageRowBytes,
                cost,
                [outerPlan.Node, innerPlan.Node],
                new PhysicalPlanMetadata(JoinKind: join.Kind) { JoinPredicates = joinPreds })
            {
                IsParallel = parallel,
            };

            yield return EngineSubstitute.FromPhysical(
                new DeliveredPlan(nlNode, outerPlan.DeliveredOrder, outerPlan.EqualityBound, parallel, IsBatchMode: false));
        }
    }

    private static IEnumerable<PhysicalPlanNode> TryBuildCorrelatedIndexSeekInner(
        RelJoin join,
        EngineGroup rightGroup,
        DeliveredPlan outerPlan,
        double outerRows,
        double distinctOuter,
        double innerRowsPerExec,
        CostModelContext ctx,
        ColRefTable colRefs)
    {
        if (join.Predicates.Count == 0 || rightGroup.SingleTable is not { } rightTable)
        {
            yield break;
        }

        var rightGet = FindBaseGet(rightGroup);
        if (rightGet is null || rightGet.TableHints?.ForceScan == true)
        {
            yield break;
        }

        var eqJoinRightCols = join.Predicates
            .Where(p => p.Operator == ComparisonOperator.Equal)
            .Select(p => colRefs.Get(p.RightCol).BaseColumnName)
            .OfType<string>()
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (eqJoinRightCols.Count == 0)
        {
            yield break;
        }

        var totalRows = Math.Max(1.0, rightGroup.BaseRows);
        var tablePages = EngineAccessHelper.EstimateTablePages(rightTable, totalRows);

        foreach (var index in rightTable.Indexes)
        {
            if (index.IsFiltered || !EngineAccessHelper.IsBTreeIndex(index) || index.KeyColumns.Count == 0
                || !EngineAccessHelper.IsIndexAllowedByHints(index, rightGet.TableHints))
            {
                continue;
            }

            if (!eqJoinRightCols.Contains(index.KeyColumns[0]))
            {
                continue;
            }

            var idxPages = EngineAccessHelper.EstimateIndexPages(rightTable, index, tablePages);
            var singleSeekCost = OperatorCostModel.CostRangeScanOrSeek(innerRowsPerExec, totalRows, idxPages, isSeek: true, ctx);
            var seekKind = index.IsClustered ? PhysicalOperatorKind.ClusteredIndexSeek : PhysicalOperatorKind.IndexSeek;
            var seekDesc = $"{(index.IsClustered ? "Clustered Index Seek" : "Index Seek")} ({index.Name ?? rightTable.QualifiedName})";

            var seekNode = new PhysicalPlanNode(
                seekKind,
                seekDesc,
                innerRowsPerExec,
                rightGroup.AverageRowBytes,
                singleSeekCost,
                [],
                new PhysicalPlanMetadata(rightTable, index)
                {
                    IsSeek = true,
                    CorrelatedInnerRowsPerExec = innerRowsPerExec,
                    CorrelatedDistinctOuterKeys = distinctOuter,
                });

            var covers = EngineAccessHelper.IndexCovers(rightTable, index, rightGet.OutputCols, colRefs);
            if (covers)
            {
                yield return seekNode;
                continue;
            }

            var lookupCost = OperatorCostModel.CostKeyOrRidLookup(innerRowsPerExec, tablePages, isOrdered: false, ctx);
            var combinedLookupCost = new OperatorCost(
                seekNode.Cost.IoCost + lookupCost.IoCost,
                seekNode.Cost.CpuCost + lookupCost.CpuCost,
                seekNode.Cost.SubtreeCost + lookupCost.SubtreeCost,
                seekNode.Cost.MemoryGrantKb + lookupCost.MemoryGrantKb,
                seekNode.Cost.SpillIoCost + lookupCost.SpillIoCost,
                0.0,
                seekNode.Cost.EffectiveSubtreeIoCost + lookupCost.EffectiveSubtreeIoCost);
            yield return new PhysicalPlanNode(
                PhysicalOperatorKind.KeyLookup,
                $"Key Lookup ({rightTable.QualifiedName})",
                innerRowsPerExec,
                rightGroup.AverageRowBytes,
                combinedLookupCost,
                [seekNode],
                new PhysicalPlanMetadata(rightTable, index)
                {
                    CorrelatedInnerRowsPerExec = innerRowsPerExec,
                    CorrelatedDistinctOuterKeys = distinctOuter,
                });
        }

        _ = outerPlan;
        _ = outerRows;
        _ = distinctOuter;
    }

    private static RelGet? FindBaseGet(EngineGroup group) =>
        group.Expressions.Select(e => e.Op).OfType<RelGet>().FirstOrDefault()
        ?? group.Expressions.Select(e => e.Op).OfType<RelSelect>().Select(s => s.Child).OfType<RelGet>().FirstOrDefault();
}
