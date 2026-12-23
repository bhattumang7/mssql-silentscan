using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using JoinHint = Microsoft.SqlServer.TransactSql.ScriptDom.JoinHint;

namespace SilentScan.Core.Optimizer.Engine.Rules;

public sealed class JoinToNestedLoopsRule : IEngineRule
{
    public int RuleId { get; set; }

    public string Name => "JoinToNestedLoops";

    public EngineRuleKind Kind => EngineRuleKind.Implementation;

    public EngineStages Stages => EngineStages.AllSearch;

    public int Promise(EngineGroupExpr expr, EngineRuleContext context) =>
        JoinImplementationPromise.ForLoops(expr, context);

    public bool Matches(EngineGroupExpr expr, EngineRuleContext context)
    {
        if (expr.Op is not RelJoin join || expr.ChildGroupIds.Count != 2)
        {
            return false;
        }

        if (!join.Allows(JoinHint.Loop) || ((context.ForceHash || context.ForceMerge) && !context.ForceLoop))
        {
            return false;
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
        var singleOuterRow = Math.Abs(leftGroup.EstimatedRows - 1.0) < 1e-12;
        var useBroadcast = parallel && singleOuterRow && ((RowGoalModel.EngineJoinType(join.Kind) - 2) & ~6) != 0;
        var parentContext = ParentContext(context);
        var applied = !parallel && join.IsApply && rightGroup.Properties.OuterRefs.Overlaps(leftGroup.Properties.OutputCols)
            ? CorrelatedExecutions(
                AppliedColumns(rightGroup, leftGroup),
                leftGroup,
                Math.Max(1.0, leftGroup.EstimatedRows),
                group.EstimatedRows,
                context)
            : null;
        var outerUnbound = !leftGroup.Properties.OuterRefs.IsEmpty;
        var childInfo = parallel
            ? null
            : LoopJoinCostModel.CalcCachedInfo(leftGroup.EstimatedRows, rightGroup.EstimatedRows, join.Kind, group.EstimatedRows, join.Predicates.Count > 0, applied?.Counts, rowGoal, parentContext, applied?.Distinct, outerUnbound, InnerKeyDistinct(join, leftGroup, rightGroup, context.CeOptions));
        var outerContext = childInfo is not null && (outerUnbound || BuildsOnItsInput(context.Memo, leftGroup))
            ? Scoped(LoopJoinChildContext.Outer(parentContext, childInfo))
            : null;
        var outerReq = context.JoinBitmaps(new RequiredProperties(outerOrderReq, parallel && !useBroadcast, rowGoal, Context: outerContext), join.Kind, 0, leftId, rightId, false);
        outerReq = context.ForJoinInput(outerReq, leftGroup);
        var outerPlan = context.OptimizeChild(leftId, outerReq);
        if (outerPlan is null)
        {
            yield break;
        }

        if (outerUnbound && childInfo is not null)
        {
            outerPlan = outerPlan with
            {
                Node = WithReboundSeekCost(outerPlan.Node, leftGroup, LoopJoinChildContext.Outer(parentContext, childInfo), ctx.EstimatedPagesCached),
            };
        }

        if (useBroadcast)
        {
            outerPlan = outerPlan with
            {
                Node = ParallelJoinExchangeRule.Broadcast(outerPlan.Node, leftGroup, leftGroup.EstimatedRows, context),
                IsParallel = true,
            };
        }

        var joinRowsPerExec = group.EstimatedRows / Math.Max(1.0, leftGroup.EstimatedRows);
        var innerRowsPerExec = Math.Max(1.0, joinRowsPerExec);
        var distinctOuter = Math.Max(1.0, Math.Min(effectiveOuterRows, rightGroup.EstimatedRows));
        var residualCostUnits = join.ResidualPredicate is not null ? 3.0 : 0.0;
        var outerReferences = rightGroup.Properties.OuterRefs.Intersect(leftGroup.Properties.OutputCols);
        var seekReferences = outerReferences.Union(ColRefSet.From(
            join.Predicates.Where(static p => p.Operator == ComparisonOperator.Equal).Select(static p => p.LeftCol)));
        var seekShape = LoopShape.Of(leftGroup, isApply: true, seekReferences);
        var joinShape = LoopShape.Of(leftGroup, join.IsApply && !outerReferences.IsEmpty, outerReferences);

        foreach (var indexSeekInner in TryBuildCorrelatedIndexSeekInner(join, rightGroup, outerPlan, new OuterExecutions(effectiveOuterRows, distinctOuter, joinRowsPerExec), ctx, context.Memo.ColRefs, context.CeOptions.EffectiveCompatibilityLevel))
        {
            if (!parallel
                && TryCostCorrelatedSeek(join, leftGroup, rightGroup, outerPlan, indexSeekInner, group.EstimatedRows, ctx, context) is { } seekCosted)
            {
                var seekNode = new PhysicalPlanNode(
                    PhysicalOperatorKind.NestedLoopsJoin,
                    $"Nested Loops ({join.Kind})",
                    group.EstimatedRows,
                    group.AverageRowBytes,
                    seekCosted.Cost,
                    [seekCosted.Outer, seekCosted.Inner],
                    seekShape.Describe(new PhysicalPlanMetadata(JoinKind: join.Kind) { JoinPredicates = EngineCardinalityBridge.ToJoinPredicates(join.Predicates, context.Memo.ColRefs) }))
                {
                    ActiveRowGoal = rowGoal,
                };
                yield return EngineSubstitute.FromPhysical(
                    new DeliveredPlan(seekNode, outerPlan.DeliveredOrder, outerPlan.EqualityBound, parallel, IsBatchMode: false));
                continue;
            }

            var seekPages = Math.Max(1.0, indexSeekInner.Details.Index?.PageCount ?? indexSeekInner.Details.Table?.DataPageCount ?? 1.0);
            if (join.Predicates.Count > 1)
            {
                seekPages = Math.Max(1.0, seekPages * LeadingKeyPagesRatio(join, leftGroup, rightGroup, indexSeekInner, context));
            }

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
                var seekRowsPerExec = indexSeekInner.EstimatedRows;
                var totalLookups = Math.Max(1.0, effectiveOuterRows * seekRowsPerExec);
                var distinctLookups = Math.Clamp(safeDistinct * seekRowsPerExec, 1.0, totalLookups);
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
                ResidualPredicateCost: residualCostUnits,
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
                seekShape.Describe(new PhysicalPlanMetadata(JoinKind: join.Kind) { JoinPredicates = joinPreds }))
            {
                IsParallel = parallel,
            };

            yield return EngineSubstitute.FromPhysical(
                new DeliveredPlan(nlNode, outerPlan.DeliveredOrder, outerPlan.EqualityBound, parallel, IsBatchMode: false));
        }

        var innerReq = useBroadcast
            ? new RequiredProperties(EquatableList<ColRefSortKey>.Empty, Parallel: true)
            : RequiredProperties.AnySerial;
        var spoolInnerReq = innerReq;
        if (childInfo is not null && !useBroadcast && BuildsOnItsInput(context.Memo, rightGroup))
        {
            var innerContext = LoopJoinChildContext.Inner(parentContext, childInfo, join.IsApply);
            innerReq = new RequiredProperties(EquatableList<ColRefSortKey>.Empty, false, childInfo.InnerRowGoal, Context: Scoped(innerContext));
            spoolInnerReq = new RequiredProperties(EquatableList<ColRefSortKey>.Empty, false, Context: Scoped(LoopJoinChildContext.Spool(innerContext)));
        }

        innerReq = context.JoinBitmaps(innerReq, join.Kind, 1, rightId, leftId, false);
        spoolInnerReq = context.JoinBitmaps(spoolInnerReq, join.Kind, 1, rightId, leftId, false);
        if (context.RequiredProperties.Halloween is { } halloween)
        {
            var innerHalloween = halloween.ForLoopInnerInput(new LoopInnerInput(
                rightGroup.Properties.Tables,
                leftGroup.Properties.Tables,
                leftGroup.EstimatedRows > 1.0,
                joinShape.IsApply,
                joinShape.ReferencesDistinct,
                join.Kind == JoinKind.LeftAntiSemi,
                join.ResidualPredicate is not null));
            innerReq = innerReq with { Halloween = innerHalloween };
            spoolInnerReq = spoolInnerReq with { Halloween = innerHalloween };
        }

        var innerPlan = context.OptimizeChild(rightId, innerReq);
        if (innerPlan is not null)
        {
            var joinPreds = EngineCardinalityBridge.ToJoinPredicates(join.Predicates, context.Memo.ColRefs);
            var vectorCosted = TryCostWithLines(
                join,
                outerPlan,
                innerPlan,
                spoolInnerReq == innerReq ? innerPlan : context.OptimizeChild(rightId, spoolInnerReq),
                group.EstimatedRows,
                rowGoal,
                parallel,
                applied,
                ctx.EstimatedPagesCached,
                rightGroup.Properties.OutputCols.Count,
                SpoolRecordBytes(rightGroup, context.Memo.ColRefs),
                ctx.AvailableMemoryBytes,
                leftGroup,
                rightGroup,
                context);
            if (vectorCosted is { } costed)
            {
                var serialInner = costed.Inner with { IsParallel = false };
                var vectorNode = new PhysicalPlanNode(
                    PhysicalOperatorKind.NestedLoopsJoin,
                    $"Nested Loops ({join.Kind})",
                    group.EstimatedRows,
                    group.AverageRowBytes,
                    costed.Cost,
                    [costed.Outer, serialInner],
                    joinShape.Describe(new PhysicalPlanMetadata(JoinKind: join.Kind) { JoinPredicates = joinPreds }))
                {
                    IsParallel = parallel,
                    ActiveRowGoal = rowGoal,
                };

                yield return EngineSubstitute.FromPhysical(
                    new DeliveredPlan(vectorNode, outerPlan.DeliveredOrder, outerPlan.EqualityBound, parallel, IsBatchMode: false));
                yield break;
            }

            foreach (var lazyOnTop in context.NoPerformanceSpool ? Array.Empty<bool>() : [false, true])
            {
                if (TryCostWithIndexSpool(join, leftId, leftGroup, rightGroup, outerPlan, innerPlan, group.EstimatedRows, rowGoal, parallel, lazyOnTop, ctx, context) is not { } spooled)
                {
                    continue;
                }

                var spoolNode = new PhysicalPlanNode(
                    PhysicalOperatorKind.NestedLoopsJoin,
                    $"Nested Loops ({join.Kind})",
                    group.EstimatedRows,
                    group.AverageRowBytes,
                    spooled.Cost,
                    [spooled.Outer, spooled.Inner],
                    seekShape.Describe(new PhysicalPlanMetadata(JoinKind: join.Kind) { JoinPredicates = joinPreds }));
                yield return EngineSubstitute.FromPhysical(
                    new DeliveredPlan(spoolNode, spooled.OuterDelivered, outerPlan.EqualityBound, parallel, IsBatchMode: false));
            }

            var joinsAboveTheInner = parallel && !join.IsApply && join.Kind is JoinKind.Inner or JoinKind.LeftOuter;
            var nlOpts = new NestedLoopsOptions(
                IsCorrelated: join.IsApply || join.Predicates.Count > 0,
                DistinctOuterKeys: distinctOuter,
                InnerRowsPerExecution: joinsAboveTheInner ? innerPlan.Node.EstimatedRows : innerRowsPerExec,
                ResidualPredicateCost: residualCostUnits);

            var cost = OperatorCostModel.CostNestedLoopsJoin(
                new JoinChildInput(outerPlan.Node.Cost, effectiveOuterRows, leftGroup.AverageRowBytes),
                innerPlan.Node.Cost,
                ctx,
                nlOpts);

            var nlNode = new PhysicalPlanNode(
                PhysicalOperatorKind.NestedLoopsJoin,
                $"Nested Loops ({join.Kind})",
                group.EstimatedRows,
                group.AverageRowBytes,
                cost,
                [outerPlan.Node, innerPlan.Node],
                joinShape.Describe(new PhysicalPlanMetadata(JoinKind: join.Kind) { JoinPredicates = joinPreds }))
            {
                IsParallel = parallel,
            };

            yield return EngineSubstitute.FromPhysical(
                new DeliveredPlan(nlNode, outerPlan.DeliveredOrder, outerPlan.EqualityBound, parallel, IsBatchMode: false));
        }
    }

    private readonly record struct LoopShape(bool IsApply, bool ReferencesDistinct, bool RewindsInner)
    {
        public static LoopShape Of(EngineGroup outer, bool isApply, ColRefSet references)
        {
            var distinct = isApply && !references.IsEmpty && outer.Properties.HasUniqueKey(references);
            return new LoopShape(isApply, distinct, outer.EstimatedRows > 1.0 && !distinct);
        }

        public PhysicalPlanMetadata Describe(PhysicalPlanMetadata metadata) =>
            metadata with { RewindsInner = RewindsInner, OuterReferencesDistinct = ReferencesDistinct };
    }

    private readonly record struct VectorCostedJoin(OperatorCost Cost, PhysicalPlanNode Inner, PhysicalPlanNode Outer);

    private static VectorCostedJoin? TryCostCorrelatedSeek(
        RelJoin join,
        EngineGroup leftGroup,
        EngineGroup rightGroup,
        DeliveredPlan outerPlan,
        PhysicalPlanNode seek,
        double outputRows,
        CostModelContext ctx,
        EngineRuleContext context)
    {
        if (join.Kind != JoinKind.Inner
            || join.ResidualPredicate is not null
            || join.Predicates.Count != 1
            || join.Predicates[0].Operator != ComparisonOperator.Equal
            || seek.Kind is not (PhysicalOperatorKind.IndexSeek or PhysicalOperatorKind.ClusteredIndexSeek)
            || seek.Details.Table is not { RowCount: > 0 } table
            || seek.Details.Index is not { } index
            || context.Memo.Catalog is { SecurityPredicates.Count: > 0 }
            || outerPlan.Node.Cost.Lines is not { } outerLines)
        {
            return null;
        }

        var innerFilter = EngineAccessHelper.FindBaseGetWithFilter(rightGroup).Filter;
        var filterFollowsSeekKey = innerFilter is not null
            && innerFilter.UsedColRefs().ToList().All(column => column == join.Predicates[0].RightCol);
        if (!filterFollowsSeekKey
            && (seek.Details.ResidualPredicate is not null || rightGroup.Stats.RowCount != rightGroup.Stats.BaseRowCount))
        {
            return null;
        }

        var outerRows = leftGroup.EstimatedRows < 1.0 ? 1.0 : leftGroup.EstimatedRows;
        var correlated = CorrelatedExecutions(ReboundColumns(join, leftGroup), leftGroup, outerRows, outputRows, context);
        if (correlated is not { } executions)
        {
            return null;
        }

        if (!JoinCeCalculator.TryColumnOverlapRatio(
                join.Predicates[0].LeftCol,
                OuterRewindHistogram.SourceStats(context.Memo, leftGroup, join.Predicates[0].LeftCol),
                join.Predicates[0].RightCol,
                rightGroup.Stats,
                context.CeOptions.IntervalTranslationLevel,
                out var pagesTouchedRatio))
        {
            return null;
        }

        var parentContext = ParentContext(context);
        var rowGoal = context.RequiredProperties.RowGoal;
        var info = LoopJoinCostModel.CalcCachedInfo(outerLines.Card, seek.EstimatedRows, join.Kind, outputRows, false, executions.Counts, rowGoal, parentContext, executions.Distinct);
        if (info is null)
        {
            return null;
        }

        var goal = SeekGoal(parentContext, info, ordered: false);
        var tablePages = EngineAccessHelper.EstimateTablePages(table, table.RowCount.Value);
        var indexPages = EngineAccessHelper.EstimateIndexPages(table, index, tablePages);
        var rowsInRange = double.MaxValue;
        var vectors = IndexSeekCostModel.Vectors(
            seek.EstimatedRows,
            table.RowCount.Value,
            indexPages,
            rowsInRange,
            ctx.EstimatedPagesCached,
            goal,
            pagesTouchedRatio);
        var seekCost = HeapScanCostModel.ToOperatorCost(vectors, seek.EstimatedRows, indexPages, seek.EstimatedRows, 0.0);
        var seekNode = seek with { Cost = seekCost };
        return CostWithInner(join, outerPlan, seekNode, outputRows, 0, info, executions.Counts, rowGoal);
    }

    private static double LeadingKeyPagesRatio(
        RelJoin join,
        EngineGroup leftGroup,
        EngineGroup rightGroup,
        PhysicalPlanNode inner,
        EngineRuleContext context)
    {
        if (inner.Details.Index is not { KeyColumns.Count: > 0 } index)
        {
            return 1.0;
        }

        foreach (var predicate in join.Predicates)
        {
            if (string.Equals(context.Memo.ColRefs.Get(predicate.RightCol).BaseColumnName, index.KeyColumns[0], StringComparison.OrdinalIgnoreCase)
                && JoinCeCalculator.TryColumnOverlapRatio(
                    predicate.LeftCol,
                    OuterRewindHistogram.SourceStats(context.Memo, leftGroup, predicate.LeftCol),
                    predicate.RightCol,
                    rightGroup.Stats,
                    context.CeOptions.IntervalTranslationLevel,
                    out var ratio))
            {
                return ratio;
            }
        }

        return 1.0;
    }

    private static InnerExecutionGoal SeekGoal(LoopJoinContext parent, LoopJoinCachedInfo info, bool ordered)
    {
        var inner = LoopJoinChildContext.Inner(parent, info, isApply: true);
        return new InnerExecutionGoal(0.0, inner.GoalRewinds, inner.GoalRebinds, ordered, inner.Executions, inner.ExecutionRows);
    }

    private readonly record struct OuterCorrelation(double Distinct, CorrelatedRewindsAndRebinds Counts);

    private static List<ColRefId> AppliedColumns(EngineGroup rightGroup, EngineGroup leftGroup)
    {
        var references = new List<int>();
        LoopJoinReferences.FindReboundHere(rightGroup.Properties.OuterRefs, leftGroup.Properties.OutputCols, references);
        return references.ConvertAll(value => new ColRefId(value));
    }

    private static List<ColRefId> ReboundColumns(RelJoin join, EngineGroup leftGroup)
    {
        var references = new List<int>();
        LoopJoinReferences.FindReboundHere(
            ColRefSet.From(join.Predicates.Select(p => p.LeftCol)),
            leftGroup.Properties.OutputCols,
            references);
        return references.ConvertAll(value => new ColRefId(value));
    }

    private static OuterCorrelation? CorrelatedExecutions(
        List<ColRefId> references,
        EngineGroup leftGroup,
        double outerRows,
        double outputRows,
        EngineRuleContext context,
        bool ordered = false)
    {
        if (references.Count == 0)
        {
            return null;
        }

        var distinct = GroupByAndSetOpCeCalculator.EstimateGroupBy(
            leftGroup.Stats, references, false, context.CeOptions).EstimatedRows;
        if (outerRows <= distinct && distinct != outerRows)
        {
            distinct = outerRows;
        }

        if (distinct < 1.0)
        {
            distinct = 1.0;
        }

        double? histogramRewinds = null;
        var uniqueOuter = !ordered && context.CeOptions.EffectiveCompatibilityLevel >= 130
            && leftGroup.Properties.HasUniqueKey(ColRefSet.From(references));
        if (uniqueOuter)
        {
            histogramRewinds = 0.0;
        }
        else if (!ordered && references.Count == 1
            && !OuterRewindHistogram.TryEstimate(context.Memo, leftGroup, references[0], context.CeOptions.EffectiveCompatibilityLevel, out histogramRewinds))
        {
            return null;
        }

        var counts = CorrelatedExecutionModel.EstimateRebindsAndRewinds(outputRows, outerRows, distinct, ordered, histogramRewinds);
        return new OuterCorrelation(distinct, counts);
    }

    private static long? SpoolRecordBytes(EngineGroup group, ColRefTable colRefs, ColRefId? extraColumn = null)
    {
        var columns = new List<RecordColumn>();
        var ids = group.Properties.OutputCols.ToList();
        if (extraColumn is { } extra && !ids.Contains(extra))
        {
            ids.Add(extra);
        }

        foreach (var id in ids)
        {
            if (RecordColumn.From(colRefs.Get(id).Type) is not { } column)
            {
                return null;
            }

            columns.Add(column);
        }

        return HashRecordWidth.TemporaryRecordBytes(columns);
    }

    private static VectorCostedJoin? TryCostWithLines(
        RelJoin join,
        DeliveredPlan outerPlan,
        DeliveredPlan innerPlan,
        DeliveredPlan? spoolInnerPlan,
        double outputRows,
        double rowGoal,
        bool parallel,
        OuterCorrelation? applied,
        double cachedPages,
        int innerColumns,
        long? spoolRecordBytes,
        double segmentMemoryBytes,
        EngineGroup leftGroup,
        EngineGroup rightGroup,
        EngineRuleContext context)
    {
        var innerCorrelated = rightGroup.Properties.OuterRefs.Overlaps(leftGroup.Properties.OutputCols);
        if (parallel
            || (innerCorrelated && applied is null)
            || !LoopJoinCostModel.IsSupported(join.Kind)
            || outerPlan.Node.Cost.Lines is not { } outerLines
            || innerPlan.Node.Cost.Lines is not { } innerLines)
        {
            return null;
        }

        var conjuncts = join.Predicates.Count;
        double? residualTreeUnits = null;
        if (join.ResidualPredicate is { } residual)
        {
            conjuncts += ScalarOp.FlattenConjuncts(residual).Count();
            residualTreeUnits = ScanPredicateCost.TryUnits(join.Predicates.Count, residual);
            if (residualTreeUnits is null)
            {
                return null;
            }
        }

        var spoolModelled = !innerCorrelated
            && join.ResidualPredicate is null
            && join.Predicates.All(p => p.Operator == ComparisonOperator.Equal)
            && spoolRecordBytes is { } rowBytes
            && (join.Kind is JoinKind.Inner or JoinKind.LeftOuter || SpoolsInnerOnly(join.IsApply, rightGroup.TableCount, leftGroup.EstimatedRows, rowBytes))
            && !context.NoPerformanceSpool;
        if (!innerCorrelated && innerLines.Pages >= cachedPages && !spoolModelled && !context.NoPerformanceSpool)
        {
            return null;
        }

        var parentContext = ParentContext(context);
        var info = LoopJoinCostModel.CalcCachedInfo(outerLines, innerLines, join.Kind, outputRows, conjuncts > 0, applied?.Counts, rowGoal, parentContext, applied?.Distinct, !leftGroup.Properties.OuterRefs.IsEmpty, InnerKeyDistinct(join, leftGroup, rightGroup, context.CeOptions));
        if (info is null)
        {
            return null;
        }

        var plain = CostWithInner(join, outerPlan, innerPlan.Node, outputRows, conjuncts, info, applied?.Counts, rowGoal, !leftGroup.Properties.OuterRefs.IsEmpty, residualTreeUnits);
        var topped = CostWithTopInner(join, leftGroup, rightGroup, outerPlan, innerPlan.Node, outputRows, outerLines, rowGoal, context);
        if (topped is not null && (plain is null || ContextTotal(topped.Value, parentContext, rowGoal) < ContextTotal(plain.Value, parentContext, rowGoal)))
        {
            plain = topped;
        }

        if (plain is null || !spoolModelled || spoolInnerPlan is null)
        {
            return plain;
        }

        var child = PreferCheaperHeapShape(spoolInnerPlan.Node, 0.0, 0.0, 0.0);
        if (child.Cost.Lines is not { } childLines)
        {
            return plain;
        }

        var extraPages = LazyTableSpoolCostModel.ExtraPages(innerPlan.Node.EstimatedRows, spoolRecordBytes!.Value, segmentMemoryBytes);
        var spoolOnly = SpoolsInnerOnly(join.IsApply, rightGroup.TableCount, leftGroup.EstimatedRows, spoolRecordBytes.Value);
        var spoolChildLines = spoolOnly ? WithChildTotals(childLines) : childLines;
        var spoolCost = LazyTableSpoolCostModel.Cost(spoolChildLines, child.Cost, innerPlan.Node.EstimatedRows, innerColumns, unbound: false, extraPages);
        if (spoolCost is null)
        {
            return plain;
        }

        var spoolNode = new PhysicalPlanNode(
            PhysicalOperatorKind.TableSpool,
            "Table Spool (Lazy Spool)",
            innerPlan.Node.EstimatedRows,
            innerPlan.Node.AverageRowBytes,
            spoolCost,
            [child],
            new PhysicalPlanMetadata());
        var spooled = CostWithInner(join, outerPlan, spoolNode, outputRows, conjuncts, info, null, rowGoal, !leftGroup.Properties.OuterRefs.IsEmpty);

        return spooled is not null && (spoolOnly || ContextTotal(spooled.Value, parentContext, rowGoal) < ContextTotal(plain.Value, parentContext, rowGoal)) ? spooled : plain;
    }

    private static bool BuildsOnItsInput(EngineMemo memo, EngineGroup group) =>
        group.TableCount > 1
        || group.Expressions.Any(expr => expr.Op is RelGroupBy or RelSort
            || (expr.Op is RelProject or RelSelect
                && expr.ChildGroupIds.Count == 1
                && BuildsOnItsInput(memo, memo.GetGroup(expr.ChildGroupIds[0]))));

    private static LoopJoinContext ParentContext(EngineRuleContext context) =>
        context.RequiredProperties.Context ?? new LoopJoinContext();

    private static LoopJoinContext? Scoped(LoopJoinContext context) =>
        context == new LoopJoinContext() ? null : context;

    private static double ContextTotal(VectorCostedJoin join, LoopJoinContext parent, double rowGoal) =>
        join.Cost.Lines!.TotalToGoal(rowGoal, parent.GoalRewinds, parent.GoalRebinds);

    private const long LargestSpoolRowBytes = 8060;

    private const double RatioOfPagesTouchedMax = 1.0;

    public static bool SpoolsInnerOnly(bool isApply, int innerTables, double outerRows, long recordBytes) =>
        !isApply && innerTables > 1 && outerRows > 1.0 && recordBytes <= LargestSpoolRowBytes;

    private static OptCostLines WithChildTotals(OptCostLines lines) =>
        lines.Vectors is not null
            ? lines
            : lines with
            {
                Vectors = new ScanCostVectors(
                    new CpuIo(lines.Initial(1.0), 0.0),
                    new CpuIo(lines.InitialAtGoal(0.0), 0.0),
                    new CpuIo(lines.Rewind(1.0), 0.0),
                    new CpuIo(lines.RewindAtGoal(0.0), 0.0),
                    new CpuIo(lines.Rebind(1.0), 0.0),
                    new CpuIo(lines.RebindAtGoal(0.0), 0.0)),
            };

    private const double UnknownInequalitySelectivity = 0.3;

    private readonly record struct IndexSpooledJoin(OperatorCost Cost, PhysicalPlanNode Inner, PhysicalPlanNode Outer, EquatableList<ColRefSortKey> OuterDelivered);

    private static IndexSpooledJoin? TryCostWithIndexSpool(
        RelJoin join,
        int leftId,
        EngineGroup leftGroup,
        EngineGroup rightGroup,
        DeliveredPlan unsortedOuter,
        DeliveredPlan innerPlan,
        double outputRows,
        double rowGoal,
        bool parallel,
        bool lazyOnTop,
        CostModelContext ctx,
        EngineRuleContext context)
    {
        if (parallel
            || rowGoal > 0.0
            || join.Kind != JoinKind.Inner
            || join.ResidualPredicate is not null
            || join.Predicates.Count != 1
            || join.Predicates[0].Operator is not (ComparisonOperator.LessThan or ComparisonOperator.LessThanOrEqual or ComparisonOperator.GreaterThan or ComparisonOperator.GreaterThanOrEqual)
            || innerPlan.Node.Cost.Lines is not { } innerLines
            || rightGroup.Stats.RowCount != rightGroup.Stats.BaseRowCount
            || SpoolRecordBytes(rightGroup, context.Memo.ColRefs) is not { } recordBytes)
        {
            return null;
        }

        var outerKey = new ColRefSortKey(join.Predicates[0].LeftCol);
        var outerRequirement = new RequiredProperties(EquatableList.Of(outerKey), false, 0.0);
        var sortedOuter = lazyOnTop ? context.OptimizeChild(leftId, context.JoinBitmaps(outerRequirement, join.Kind, 0, leftId, rightGroup.GroupId, false)) : unsortedOuter;
        if (sortedOuter is null)
        {
            return null;
        }

        var outerNode = sortedOuter.Node;
        var outerLines = outerNode.Cost.Lines;
        if (outerLines is null)
        {
            var total = outerNode.Cost.SubtreeCost;
            outerLines = OptCostLines.FromTotals(total, total, 0.0, 0.0, 0.0, 0.0, outerNode.EstimatedRows, new CpuIo(outerNode.Cost.CpuCost, outerNode.Cost.IoCost));
            outerNode = outerNode with { Cost = outerNode.Cost with { Lines = outerLines } };
        }

        var outerRows = leftGroup.EstimatedRows < 1.0 ? 1.0 : leftGroup.EstimatedRows;
        if (CorrelatedExecutions(ReboundColumns(join, leftGroup), leftGroup, outerRows, outputRows, context, ordered: lazyOnTop) is not { } executions)
        {
            return null;
        }

        var child = PreferCheaperHeapShape(innerPlan.Node, 0.0, 0.0, 0.0);
        if (child.Cost.Lines is not { } childLines)
        {
            return null;
        }

        var perExecution = Math.Max(1.0, rightGroup.BaseRows * UnknownInequalitySelectivity);
        var indexRecordBytes = SpoolRecordBytes(rightGroup, context.Memo.ColRefs, join.Predicates[0].RightCol) ?? recordBytes;
        if (!JoinCeCalculator.TryColumnOverlapRatio(
                join.Predicates[0].LeftCol,
                OuterRewindHistogram.SourceStats(context.Memo, leftGroup, join.Predicates[0].LeftCol),
                join.Predicates[0].RightCol,
                rightGroup.Stats,
                context.CeOptions.IntervalTranslationLevel,
                out var pagesTouchedRatio))
        {
            return null;
        }

        var parentContext = ParentContext(context);
        var info = LoopJoinCostModel.CalcCachedInfo(outerLines.Card, perExecution, join.Kind, outputRows, true, executions.Counts, 0.0, parentContext, executions.Distinct);
        if (info is null)
        {
            return null;
        }

        var goal = SeekGoal(parentContext, info, lazyOnTop);
        var indexCost = IndexSpoolCostModel.Cost(childLines, child.Cost, innerPlan.Node.EstimatedRows, perExecution, indexRecordBytes, ctx.EstimatedPagesCached, goal, pagesTouchedRatio);
        if (indexCost?.Lines is null)
        {
            return null;
        }

        var indexNode = new PhysicalPlanNode(
            PhysicalOperatorKind.IndexSpool,
            "Index Spool (Eager Spool)",
            perExecution,
            innerPlan.Node.AverageRowBytes,
            indexCost,
            [child],
            new PhysicalPlanMetadata());
        var extraPages = LazyTableSpoolCostModel.ExtraPages(perExecution, recordBytes, ctx.AvailableMemoryBytes);
        var spoolCost = lazyOnTop
            ? LazyTableSpoolCostModel.Cost(indexCost.Lines, indexCost, perExecution, rightGroup.Properties.OutputCols.Count, unbound: true, extraPages)
            : indexCost;
        if (spoolCost?.Lines is null)
        {
            return null;
        }

        var spoolNode = !lazyOnTop ? indexNode : new PhysicalPlanNode(
            PhysicalOperatorKind.TableSpool,
            "Table Spool (Lazy Spool)",
            perExecution,
            innerPlan.Node.AverageRowBytes,
            spoolCost,
            [indexNode],
            new PhysicalPlanMetadata());
        var sorted = sortedOuter with { Node = outerNode };
        return CostWithInner(join, sorted, spoolNode, outputRows, 1, info, executions.Counts, 0.0) is { } costed
            ? new IndexSpooledJoin(costed.Cost, costed.Inner, costed.Outer, sortedOuter.DeliveredOrder)
            : null;
    }

    private static VectorCostedJoin? CostWithTopInner(
        RelJoin join,
        EngineGroup leftGroup,
        EngineGroup rightGroup,
        DeliveredPlan outerPlan,
        PhysicalPlanNode inner,
        double outputRows,
        OptCostLines outerLines,
        double rowGoal,
        EngineRuleContext context)
    {
        if (join.Kind != JoinKind.LeftAntiSemi
            || join.ResidualPredicate is not null
            || join.Predicates.Count != 1
            || join.Predicates[0].Operator != ComparisonOperator.Equal
            || inner.Kind != PhysicalOperatorKind.TableScan
            || inner.Details.HeapScanAlternate is not { } alternate
            || inner.Cost.Lines is null
            || alternate.Cost.Lines is null
            || rightGroup.Stats.RowCount != rightGroup.Stats.BaseRowCount
            || !rightGroup.Stats.ColumnStats.TryGetValue(join.Predicates[0].RightCol, out var rightColumn)
            || HistogramDistinctCount(rightColumn) is not { } histogramDistinct
            || CollateUnequalColumns.IsConvertedUnequally(
                context.Memo.ColRefs.Get(join.Predicates[0].RightCol).Type,
                context.Memo.ColRefs.Get(join.Predicates[0].LeftCol).Type))
        {
            return null;
        }

        var outerRows = leftGroup.EstimatedRows < 1.0 ? 1.0 : leftGroup.EstimatedRows;
        if (CorrelatedExecutions(ReboundColumns(join, leftGroup), leftGroup, outerRows, outputRows, context) is not { } executions)
        {
            return null;
        }

        var cardPerExecution = Math.Max(1.0, rightGroup.BaseRows * Math.Min(1.0, 1.0 / histogramDistinct));
        if (cardPerExecution >= inner.EstimatedRows)
        {
            return null;
        }

        var units = LoopJoinCostModel.ResidualPredicateUnits(1);
        var filteredFirst = FilteredScan(inner, cardPerExecution, units);
        var filteredSecond = FilteredScan(alternate, cardPerExecution, units);
        if (filteredFirst is null || filteredSecond is null)
        {
            return null;
        }

        var scan = HeapScanCostModel.AlternateWins(filteredSecond.Cost, filteredFirst.Cost, 0.0, executions.Counts.Rebinds, 0.0)
            ? filteredSecond
            : filteredFirst;
        var scanLines = scan.Cost.Lines!;
        var topCost = TopCostModel.Cost(scanLines, scan.Cost, 1.0, 0.0, false, true);
        if (topCost?.Lines is not { } topLines)
        {
            return null;
        }

        var info = LoopJoinCostModel.CalcCachedInfo(outerLines, topLines, join.Kind, outputRows, false, executions.Counts, rowGoal, ParentContext(context));
        if (info is null)
        {
            return null;
        }

        var shownRewinds = info.RewindsAtGoal + info.RebindsAtGoal;
        var shownScan = scan with
        {
            EstimatedRows = 1.0,
            Cost = scan.Cost with { SubtreeCost = scanLines.Displayed().TotalToGoal(1.0, shownRewinds, 0.0) },
            Metadata = scan.Details with { PushedFilterCost = 0.0 },
            EstimatedRewinds = shownRewinds,
            EstimatedRebinds = 0.0,
        };
        var topNode = new PhysicalPlanNode(
            PhysicalOperatorKind.Top,
            "Top",
            1.0,
            inner.AverageRowBytes,
            topCost,
            [shownScan],
            new PhysicalPlanMetadata(TopN: 1));
        return CostWithInner(join, outerPlan, topNode, outputRows, 0, info, executions.Counts, rowGoal);
    }

    private static double? InnerKeyDistinct(RelJoin join, EngineGroup left, EngineGroup right, CardinalityModelOptions ceOptions)
    {
        if (left.Properties.OuterRefs.IsEmpty)
        {
            return null;
        }

        var keys = join.Predicates.Where(static p => p.Operator == ComparisonOperator.Equal).ToList();
        if (keys.Count == 0 || !left.Properties.HasUniqueKey(ColRefSet.From(keys.Select(static p => p.LeftCol))))
        {
            return null;
        }

        var inner = keys.Select(static p => p.RightCol).Distinct().ToList();
        return GroupByAndSetOpCeCalculator.EstimateGroupBy(right.Stats, inner, false, ceOptions).EstimatedRows;
    }

    private static double? HistogramDistinctCount(ColRefStatInfo column)
    {
        if (column.LeadingStats is not { HistogramSteps.Count: > 0 } stats)
        {
            return null;
        }

        var distinct = stats.HistogramSteps.Sum(s => s.DistinctRangeRows + (s.EqualRows > 0 ? 1.0 : 0.0));
        return distinct >= 1.0 ? distinct : null;
    }

    private static OptCostLines? GoalFilteredLines(OptCostLines baseLines, double card, double units)
    {
        if (baseLines.Vectors is null || baseLines.PredicateCpu != 0.0)
        {
            return null;
        }

        var rowsFirst = OptCostLines.RowsAtGoal(baseLines.Card, baseLines.RowsRead / card);
        var rowsLast = OptCostLines.RowsAtGoal(baseLines.Card, 0.0);
        var predicateFirst = ScanPredicateCost.PerExecutionCpu(rowsFirst, units);
        var predicateLast = ScanPredicateCost.PerExecutionCpu(baseLines.RowsRead, units);

        OptCostLines Build(double firstShift, double lastShift) => OptCostLines.FromTotals(
            baseLines.Initial(rowsFirst) + firstShift,
            baseLines.Initial(rowsLast) + lastShift,
            baseLines.Rewind(rowsFirst) + firstShift,
            baseLines.Rewind(rowsLast) + lastShift,
            baseLines.Rebind(rowsFirst) + firstShift,
            baseLines.Rebind(rowsLast) + lastShift,
            card,
            baseLines.InitialLastRow) with { RowsRead = baseLines.RowsRead, Pages = baseLines.Pages };

        return Build(predicateFirst, predicateLast) with { PredicateCpu = predicateLast, DisplayedLines = Build(0.0, 0.0) };
    }

    private static PhysicalPlanNode? FilteredScan(PhysicalPlanNode scan, double card, double units)
    {
        var baseLines = scan.Cost.Lines!;
        var lines = card > 1.0
            ? GoalFilteredLines(baseLines, card, units)
            : baseLines.WithCard(card)?.WithPredicateCpu(ScanPredicateCost.PerExecutionCpu(baseLines.RowsRead, units));
        if (lines is null)
        {
            return null;
        }

        return scan with
        {
            EstimatedRows = card,
            Cost = scan.Cost with { SubtreeCost = lines.Displayed().InitialAtGoal(0.0), Lines = lines },
        };
    }

    internal static PhysicalPlanNode PreferCheaperHeapShape(PhysicalPlanNode inner, double rowGoal, double rewinds, double rebinds)
    {
        if (inner.Details.HeapScanAlternate is { } alternate
            && alternate.Cost.Lines is not null
            && inner.Cost.Lines is not null
            && HeapScanCostModel.AlternateWins(alternate.Cost, inner.Cost, rowGoal, rewinds, rebinds))
        {
            return alternate with
            {
                Metadata = new PhysicalPlanMetadata(alternate.Details.Table) { HeapScanAlternate = inner, PushedFilterCost = alternate.Details.PushedFilterCost },
            };
        }

        return inner;
    }

    private static VectorCostedJoin? CostWithInner(
        RelJoin join,
        DeliveredPlan outerPlan,
        PhysicalPlanNode candidate,
        double outputRows,
        int conjuncts,
        LoopJoinCachedInfo info,
        CorrelatedRewindsAndRebinds? correlated = null,
        double rowGoal = 0.0,
        bool outerHasUnboundParameters = false,
        double? residualTreeUnits = null)
    {
        var inner = candidate.Kind == PhysicalOperatorKind.TableSpool
            ? candidate
            : PreferCheaperHeapShape(candidate, info.InnerRowGoal, info.RewindsAtGoal, info.RebindsAtGoal);
        var outerRepeats = info.GoalRewinds + info.GoalRebinds > 0.0;
        var outerNode = outerRepeats
            ? PreferCheaperHeapShape(outerPlan.Node, info.OuterRowGoal, info.GoalRewinds, info.GoalRebinds)
            : outerPlan.Node;
        var result = LoopJoinCostModel.Combine(
            outerNode.Cost.Lines!,
            inner.Cost.Lines!,
            join.Kind,
            outputRows,
            conjuncts,
            outerNode.Cost.MemoryGrantKb,
            inner.Cost.MemoryGrantKb,
            outerNode.Cost.SpillIoCost,
            inner.Cost.SpillIoCost,
            outerNode.Cost.EffectiveSubtreeIoCost,
            inner.Cost.EffectiveSubtreeIoCost,
            correlated,
            rowGoal,
            outerHasUnboundParameters,
            residualTreeUnits);
        if (result is null)
        {
            return null;
        }

        var innerScanUnderFilter = correlated is not null && HoldsNoParameter(inner);
        var innerRewinds = innerScanUnderFilter ? CorrelatedExecutionModel.Handle(info.RewindsAtGoal + info.RebindsAtGoal) : info.RewindsAtGoal;
        var innerRebinds = innerScanUnderFilter ? 0.0 : info.RebindsAtGoal;
        var displayedSubtree = inner.Cost.Lines!.Displayed().TotalToGoal(info.InnerRowGoal, innerRewinds, innerRebinds);
        var shown = inner with
        {
            Cost = inner.Cost with { SubtreeCost = displayedSubtree },
            Metadata = inner.Details with { PushedFilterCost = 0.0 },
            EstimatedRewinds = innerRewinds,
            EstimatedRebinds = innerRebinds,
        };
        var shownOuter = outerNode;
        if (rowGoal > 0.0 || outerRepeats)
        {
            var outerScanUnderFilter = outerHasUnboundParameters && HoldsNoParameter(shownOuter);
            var outerRewinds = outerScanUnderFilter ? CorrelatedExecutionModel.Handle(info.GoalRewinds + info.GoalRebinds) : info.GoalRewinds;
            var outerRebinds = outerScanUnderFilter ? 0.0 : info.GoalRebinds;
            shownOuter = shownOuter with
            {
                Cost = shownOuter.Cost with { SubtreeCost = shownOuter.Cost.Lines!.Displayed().TotalToGoal(info.OuterRowGoal, outerRewinds, outerRebinds) },
                Metadata = shownOuter.Details with { PushedFilterCost = 0.0 },
                EstimatedRewinds = outerRewinds,
                EstimatedRebinds = outerRebinds,
            };
        }
        if (inner.Kind == PhysicalOperatorKind.IndexSpool)
        {
            shown = shown with { Children = inner.Children.Select(ShownAtInitial).ToList() };
        }

        if (inner.Kind == PhysicalOperatorKind.TableSpool)
        {
            var spoolChild = inner.Children[0];
            shown = shown with { Children = [ShownAtInitial(spoolChild)] };
        }

        if (inner.Kind is PhysicalOperatorKind.Sort or PhysicalOperatorKind.StreamAggregate or PhysicalOperatorKind.HashAggregate or PhysicalOperatorKind.Filter
            && info.RewindsAtGoal + info.RebindsAtGoal > 0.0)
        {
            var childKeepsRebinds = correlated is not null && inner.Kind != PhysicalOperatorKind.Filter;
            shown = shown with
            {
                Children = shown.Children
                    .Select(child => ShownRepeated(child, info.RewindsAtGoal, info.RebindsAtGoal, childKeepsRebinds))
                    .ToList(),
            };
        }

        return new VectorCostedJoin(result.Cost, shown, shownOuter);
    }

    private static bool HoldsNoParameter(PhysicalPlanNode node) =>
        node.Kind is PhysicalOperatorKind.TableScan or PhysicalOperatorKind.ClusteredIndexScan or PhysicalOperatorKind.IndexScan;

    internal static PhysicalPlanNode UnderItsFilter(PhysicalPlanNode node)
    {
        if (!HoldsNoParameter(node) || node.Cost.Lines is not { } lines)
        {
            return node;
        }

        var alternate = node.Details.HeapScanAlternate;
        return node with
        {
            Cost = node.Cost with { Lines = lines.RebindsAsRewinds() },
            Metadata = alternate?.Cost.Lines is { } alternateLines
                ? node.Details with { HeapScanAlternate = alternate with { Cost = alternate.Cost with { Lines = alternateLines.RebindsAsRewinds() } } }
                : node.Metadata,
        };
    }

    private static PhysicalPlanNode ShownRepeated(PhysicalPlanNode node, double rewinds, double rebinds, bool unbound)
    {
        var shownRewinds = unbound ? rewinds : CorrelatedExecutionModel.Handle(rewinds + rebinds);
        var shownRebinds = unbound ? rebinds : 0.0;
        if (node.Cost.Lines is not { } lines)
        {
            return node;
        }

        return node with
        {
            Cost = node.Cost with { SubtreeCost = lines.Displayed().TotalToGoal(0.0, shownRewinds, shownRebinds) },
            Metadata = node.Details with { PushedFilterCost = 0.0 },
            EstimatedRewinds = shownRewinds,
            EstimatedRebinds = shownRebinds,
            Children = node.Kind is PhysicalOperatorKind.Sort or PhysicalOperatorKind.StreamAggregate or PhysicalOperatorKind.HashAggregate
                ? node.Children.Select(child => ShownRepeated(child, shownRewinds, shownRebinds, unbound)).ToList()
                : node.Children,
        };
    }

    private static PhysicalPlanNode WithReboundSeekCost(
        PhysicalPlanNode seek,
        EngineGroup group,
        LoopJoinContext goal,
        double cachedPages)
    {
        if (seek.Kind is not (PhysicalOperatorKind.IndexSeek or PhysicalOperatorKind.ClusteredIndexSeek)
            || seek.Details.ResidualPredicate is not null
            || seek.Details.Table is not { RowCount: > 0 } table
            || seek.Details.Index is not { } index
            || group.Expressions.Count == 0
            || group.Expressions[0].Op is not RelSelect { Predicate: ScaComp { Operator: ComparisonOperator.Equal, Left: ScaColRef left, Right: ScaColRef right } })
        {
            return seek;
        }

        var outerRefs = group.Properties.OuterRefs;
        if (!outerRefs.Contains(left.ColRef) && !outerRefs.Contains(right.ColRef))
        {
            return seek;
        }

        var tablePages = EngineAccessHelper.EstimateTablePages(table, table.RowCount.Value);
        var indexPages = EngineAccessHelper.EstimateIndexPages(table, index, tablePages);
        var vectors = IndexSeekCostModel.Vectors(
            seek.EstimatedRows,
            table.RowCount.Value,
            indexPages,
            double.MaxValue,
            cachedPages,
            new InnerExecutionGoal(0.0, goal.GoalRewinds, goal.GoalRebinds, false, goal.Executions, goal.ExecutionRows),
            RatioOfPagesTouchedMax);
        return seek with { Cost = HeapScanCostModel.ToOperatorCost(vectors, seek.EstimatedRows, indexPages, seek.EstimatedRows, 0.0) };
    }

    private static PhysicalPlanNode ShownAtInitial(PhysicalPlanNode node) =>
        node.Cost.Lines is not { } lines
            ? node
            : node with
            {
                Cost = node.Cost with { SubtreeCost = lines.Displayed().TotalToGoal(0.0, 0.0, 0.0) },
                Metadata = node.Details with { PushedFilterCost = 0.0 },
                EstimatedRewinds = 0.0,
                EstimatedRebinds = 0.0,
                Children = node.Kind == PhysicalOperatorKind.IndexSpool ? node.Children.Select(ShownAtInitial).ToList() : node.Children,
            };

    private readonly record struct OuterExecutions(double OuterRows, double DistinctOuter, double JoinRowsPerExec);

    private static IEnumerable<PhysicalPlanNode> TryBuildCorrelatedIndexSeekInner(
        RelJoin join,
        EngineGroup rightGroup,
        DeliveredPlan outerPlan,
        OuterExecutions executions,
        CostModelContext ctx,
        ColRefTable colRefs,
        int compatibilityLevel)
    {
        var (outerRows, distinctOuter, joinRowsPerExec) = executions;

        if (join.Predicates.Count == 0 || rightGroup.SingleTable is not { } rightTable)
        {
            yield break;
        }

        var (rightGet, innerFilter) = EngineAccessHelper.FindBaseGetWithFilter(rightGroup);
        if (rightGet is null || rightGet.TableHints?.ForceScan == true)
        {
            yield break;
        }

        var seekableByRightCol = new Dictionary<string, List<JoinColPredicate>>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in join.Predicates)
        {
            if (p.Operator is ComparisonOperator.Equal or ComparisonOperator.GreaterThan or ComparisonOperator.GreaterThanOrEqual or ComparisonOperator.LessThan or ComparisonOperator.LessThanOrEqual
                && colRefs.Get(p.RightCol).BaseColumnName is { } rightName
                && EngineAccessHelper.CanJoinColumnsSeek(p.RightCol, p.LeftCol, colRefs, compatibilityLevel))
            {
                if (!seekableByRightCol.TryGetValue(rightName, out var list))
                {
                    list = [];
                    seekableByRightCol[rightName] = list;
                }

                list.Add(p);
            }
        }

        if (seekableByRightCol.Count == 0)
        {
            yield break;
        }

        var totalRows = Math.Max(1.0, rightGroup.BaseRows);
        var innerRowsPerExec = Math.Max(1.0, joinRowsPerExec);
        var innerSelectivity = innerFilter is null ? 1.0 : Math.Clamp(rightGroup.EstimatedRows / totalRows, 1.0 / totalRows, 1.0);
        var independentSeekRows = Math.Clamp(joinRowsPerExec / innerSelectivity, 1.0, totalRows);
        var tablePages = EngineAccessHelper.EstimateTablePages(rightTable, totalRows);
        var requiredCols = rightGroup.Properties.OutputCols.Count > 0
            ? rightGroup.Properties.OutputCols.ToList()
            : rightGet.OutputCols.ToList();

        foreach (var index in rightTable.Indexes)
        {
            if (index.IsFiltered || !EngineAccessHelper.IsBTreeIndex(index) || index.KeyColumns.Count == 0
                || !EngineAccessHelper.IsIndexAllowedByHints(index, rightGet.TableHints))
            {
                continue;
            }

            if (!seekableByRightCol.TryGetValue(index.KeyColumns[0], out var leadPreds)
                || leadPreds.All(p => p.Operator is not (ComparisonOperator.Equal or ComparisonOperator.GreaterThan or ComparisonOperator.GreaterThanOrEqual or ComparisonOperator.LessThan or ComparisonOperator.LessThanOrEqual)))
            {
                continue;
            }

            var filterFollowsSeekKey = innerFilter is not null
                && join.Kind is JoinKind.Inner or JoinKind.LeftOuter
                && innerFilter.UsedColRefs().ToList().All(column => leadPreds.Any(p => p.Operator == ComparisonOperator.Equal && p.RightCol == column));
            var seekRowsPerExec = filterFollowsSeekKey ? Math.Clamp(joinRowsPerExec, 1.0, totalRows) : independentSeekRows;
            var idxPages = EngineAccessHelper.EstimateIndexPages(rightTable, index, tablePages);
            var singleSeekCost = OperatorCostModel.CostRangeScanOrSeek(seekRowsPerExec, totalRows, idxPages, isSeek: true, ctx);
            var seekKind = index.IsClustered ? PhysicalOperatorKind.ClusteredIndexSeek : PhysicalOperatorKind.IndexSeek;
            var seekDesc = $"{(index.IsClustered ? "Clustered Index Seek" : "Index Seek")} ({index.Name ?? rightTable.QualifiedName})";

            var innerResidual = innerFilter is not null
                ? EngineCardinalityBridge.ToFilterPredicate(innerFilter, colRefs)
                : null;
            var seekNode = new PhysicalPlanNode(
                seekKind,
                seekDesc,
                seekRowsPerExec,
                rightGroup.AverageRowBytes,
                singleSeekCost,
                [],
                new PhysicalPlanMetadata(rightTable, index)
                {
                    IsSeek = true,
                    ResidualPredicate = innerResidual,
                    CorrelatedInnerRowsPerExec = seekRowsPerExec,
                    CorrelatedDistinctOuterKeys = distinctOuter,
                });

            var covers = EngineAccessHelper.IndexCovers(rightTable, index, requiredCols, colRefs);
            if (covers)
            {
                yield return innerFilter is not null && innerResidual is null
                    ? WrapCorrelatedFilter(seekNode, innerRowsPerExec, rightGroup.AverageRowBytes, ctx)
                    : seekNode;
                continue;
            }

            var lookupCost = OperatorCostModel.CostKeyOrRidLookup(seekRowsPerExec, tablePages, isOrdered: false, ctx);
            var combinedLookupCost = new OperatorCost(
                seekNode.Cost.IoCost + lookupCost.IoCost,
                seekNode.Cost.CpuCost + lookupCost.CpuCost,
                seekNode.Cost.SubtreeCost + lookupCost.SubtreeCost,
                seekNode.Cost.MemoryGrantKb + lookupCost.MemoryGrantKb,
                seekNode.Cost.SpillIoCost + lookupCost.SpillIoCost,
                0.0,
                seekNode.Cost.EffectiveSubtreeIoCost + lookupCost.EffectiveSubtreeIoCost);
            var lookupNode = new PhysicalPlanNode(
                PhysicalOperatorKind.KeyLookup,
                $"Key Lookup ({rightTable.QualifiedName})",
                seekRowsPerExec,
                rightGroup.AverageRowBytes,
                combinedLookupCost,
                [seekNode],
                new PhysicalPlanMetadata(rightTable, index)
                {
                    CorrelatedInnerRowsPerExec = seekRowsPerExec,
                    CorrelatedDistinctOuterKeys = distinctOuter,
                });
            yield return innerFilter is not null
                ? WrapCorrelatedFilter(lookupNode, innerRowsPerExec, rightGroup.AverageRowBytes, ctx, innerResidual)
                : lookupNode;
        }

        _ = outerPlan;
        _ = outerRows;
    }

    private static PhysicalPlanNode WrapCorrelatedFilter(
        PhysicalPlanNode child,
        double outRows,
        int avgRowBytes,
        CostModelContext ctx,
        IFilterPredicate? predicate = null) =>
        new(
            PhysicalOperatorKind.Filter,
            "Filter",
            outRows,
            avgRowBytes,
            OperatorCostModel.CostFilter(child.Cost, outRows, ctx, childHasUnboundParameters: true),
            [child],
            new PhysicalPlanMetadata() { Predicate = predicate });
}
