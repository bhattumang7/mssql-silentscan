using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Costing;

namespace SilentScan.Core.Optimizer.Cascades;

public static class CascadesOptimizer
{
    private const double Search0StopThreshold = 0.2;

    private const double Search1StopThreshold = 1.0;

    private readonly record struct JoinHintFlags(bool ForceHash, bool ForceMerge, bool ForceLoop)
    {
        public bool HasAny => ForceHash || ForceMerge || ForceLoop;
    }

    private sealed record SearchSettings(
        bool AllowMergeJoin,
        bool AllowJoinCommute,
        bool Parallel,
        JoinHintFlags JoinHints,
        CardinalityModelOptions CeOptions,
        bool DisableRowGoal = false)
    {
        public CostModelContext EffectiveCostContext(CostModelContext baseCtx) =>
            Parallel ? baseCtx : baseCtx with { EffectiveDop = 1 };
    }

    public static OptimizationResult Optimize(
        SelectStatement statement,
        DatabaseCatalog catalog,
        CardinalityModelOptions ceOptions,
        CostModelContext costContext,
        IList<OptimizerHint>? hints = null)
    {
        ArgumentNullException.ThrowIfNull(statement);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(ceOptions);
        ArgumentNullException.ThrowIfNull(costContext);

        var logicalTree = QueryToLogicalTreeBuilder.Build(statement, catalog);
        return OptimizeLogical(logicalTree, ceOptions, costContext, hints);
    }

    public static OptimizationResult OptimizeLogical(
        ILogicalOp rootOp,
        CardinalityModelOptions ceOptions,
        CostModelContext costContext,
        IList<OptimizerHint>? hints = null)
    {
        ArgumentNullException.ThrowIfNull(rootOp);
        ArgumentNullException.ThrowIfNull(ceOptions);
        ArgumentNullException.ThrowIfNull(costContext);

        if (rootOp is LogUnmodeled unmodeled)
        {
            return new OptimizationResult(null, OptimizationStage.Unmodeled, true, unmodeled.Reason);
        }

        var memo = new CascadesMemo();
        var rootGroupId = memo.InsertLogicalTree(rootOp, ceOptions);
        var rootGroup = memo.GetGroup(rootGroupId);

        var effectiveHints = hints ?? [];
        var joinHints = new JoinHintFlags(
            HasJoinHint(effectiveHints, OptimizerHintKind.HashJoin),
            HasJoinHint(effectiveHints, OptimizerHintKind.MergeJoin),
            HasJoinHint(effectiveHints, OptimizerHintKind.LoopJoin));
        var disableRowGoal = StatementHints.UsesHint(effectiveHints, "DISABLE_OPTIMIZER_ROWGOAL")
            || StatementHints.QueryTraceOnFlags(effectiveHints).Contains(4138);
        var rootRowGoal = disableRowGoal ? 0.0 : ExtractFastRowGoal(effectiveHints);

        if (TryRunTrivialPlan(memo, rootGroupId, rootOp, joinHints, ceOptions, costContext, disableRowGoal, rootRowGoal, out var trivialResult))
        {
            return trivialResult;
        }

        PhysicalPlanNode? bestPlan = null;
        OptimizationStage completedStage;

        if (rootGroup.TableCount >= 3)
        {
            ClearWinners(memo);
            var s0 = new SearchSettings(false, false, false, joinHints, ceOptions, disableRowGoal);
            bestPlan = OptimizeGroup(memo, rootGroupId, new PhysicalProperties([], Parallel: false, rootRowGoal), s0, costContext);
            completedStage = OptimizationStage.Search0;
            if (bestPlan is not null && bestPlan.Cost.SubtreeCost <= Search0StopThreshold)
            {
                return new OptimizationResult(bestPlan, completedStage, false);
            }
        }

        var forceOrder = HasJoinHint(effectiveHints, OptimizerHintKind.ForceOrder);
        var commuteInSearch1 = !forceOrder && rootGroup.TableCount <= 4;
        if (commuteInSearch1)
        {
            ExploreMemo(memo, ceOptions);
        }

        (bestPlan, completedStage) = RunSearch1(memo, rootGroupId, bestPlan, commuteInSearch1, joinHints, ceOptions, costContext, disableRowGoal, rootRowGoal);
        if (bestPlan is not null && bestPlan.Cost.SubtreeCost <= Search1StopThreshold)
        {
            return new OptimizationResult(bestPlan, completedStage, false);
        }

        if (rootGroup.TableCount >= 5)
        {
            (bestPlan, completedStage) = RunSearch2(memo, rootGroupId, bestPlan, !forceOrder, joinHints, costContext, ceOptions, disableRowGoal, rootRowGoal);
        }

        return new OptimizationResult(bestPlan, completedStage, bestPlan is null, bestPlan is null ? "No valid physical plan found." : null);
    }

    private static bool TryRunTrivialPlan(
        CascadesMemo memo,
        int rootGroupId,
        ILogicalOp rootOp,
        JoinHintFlags joinHints,
        CardinalityModelOptions ceOptions,
        CostModelContext costContext,
        bool disableRowGoal,
        double rootRowGoal,
        out OptimizationResult result)
    {
        var rootGroup = memo.GetGroup(rootGroupId);
        if (rootGroup.TableCount < 2 && !joinHints.HasAny && rootOp is LogGet or LogSelect or LogSort or LogTop)
        {
            var trivialSettings = new SearchSettings(false, false, false, default, ceOptions, disableRowGoal);
            var trivialPlan = OptimizeGroup(memo, rootGroupId, new PhysicalProperties([], Parallel: false, rootRowGoal), trivialSettings, costContext);
            if (trivialPlan is not null && (trivialPlan.Cost.SubtreeCost < 0.1 || trivialPlan.Cost.SubtreeCost <= costContext.CostThresholdForParallelism))
            {
                result = new OptimizationResult(trivialPlan, OptimizationStage.TrivialPlan, false);
                return true;
            }
        }

        result = null!;
        return false;
    }

    private static (PhysicalPlanNode? Plan, OptimizationStage Stage) RunSearch1(
        CascadesMemo memo,
        int rootGroupId,
        PhysicalPlanNode? bestSoFar,
        bool allowCommute,
        JoinHintFlags joinHints,
        CardinalityModelOptions ceOptions,
        CostModelContext costContext,
        bool disableRowGoal,
        double rootRowGoal)
    {
        ClearWinners(memo);
        var s1Serial = new SearchSettings(true, allowCommute, false, joinHints, ceOptions, disableRowGoal);
        var bestPlan = PickCheaper(bestSoFar, OptimizeGroup(memo, rootGroupId, new PhysicalProperties([], Parallel: false, rootRowGoal), s1Serial, costContext));
        var completedStage = OptimizationStage.Search1Serial;

        if (bestPlan is not null
            && costContext.EffectiveDop > 1
            && bestPlan.Cost.SubtreeCost > costContext.CostThresholdForParallelism)
        {
            ClearWinners(memo);
            var s1Parallel = new SearchSettings(true, allowCommute, true, joinHints, ceOptions, disableRowGoal);
            var parallelChild = OptimizeGroup(memo, rootGroupId, new PhysicalProperties([], Parallel: true, rootRowGoal), s1Parallel, costContext);
            var gathered = WrapWithGatherIfParallel(parallelChild, costContext.EffectiveDop);
            if (gathered is not null && gathered.Cost.SubtreeCost < bestPlan.Cost.SubtreeCost)
            {
                bestPlan = gathered;
                completedStage = OptimizationStage.Search1Parallel;
            }
        }

        return (bestPlan, completedStage);
    }

    private static (PhysicalPlanNode? Plan, OptimizationStage Stage) RunSearch2(
        CascadesMemo memo,
        int rootGroupId,
        PhysicalPlanNode? bestSoFar,
        bool allowCommute,
        JoinHintFlags joinHints,
        CostModelContext costContext,
        CardinalityModelOptions ceOptions,
        bool disableRowGoal,
        double rootRowGoal)
    {
        if (allowCommute)
        {
            ExploreMemo(memo, ceOptions);
        }

        ClearWinners(memo);
        var s2Serial = new SearchSettings(true, allowCommute, false, joinHints, ceOptions, disableRowGoal);
        var s2Best = PickCheaper(bestSoFar, OptimizeGroup(memo, rootGroupId, new PhysicalProperties([], false, rootRowGoal), s2Serial, costContext));

        var allowParallel = costContext.EffectiveDop > 1 && (s2Best?.Cost.SubtreeCost ?? double.MaxValue) > costContext.CostThresholdForParallelism;
        if (allowParallel)
        {
            ClearWinners(memo);
            var s2Parallel = new SearchSettings(true, allowCommute, true, joinHints, ceOptions, disableRowGoal);
            var s2ParPlan = OptimizeGroup(memo, rootGroupId, new PhysicalProperties([], true, rootRowGoal), s2Parallel, costContext);
            s2ParPlan = WrapWithGatherIfParallel(s2ParPlan, costContext.EffectiveDop);
            s2Best = PickCheaper(s2Best, s2ParPlan);
        }

        return (s2Best, OptimizationStage.Search2);
    }

    private static double ExtractFastRowGoal(IList<OptimizerHint> hints)
    {
        foreach (var hint in hints.OfType<LiteralOptimizerHint>())
        {
            if (hint.HintKind == OptimizerHintKind.Fast
                && long.TryParse(hint.Value?.Value, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n)
                && n > 0)
            {
                return n;
            }
        }

        return 0.0;
    }

    private static bool HasJoinHint(IList<OptimizerHint> hints, OptimizerHintKind kind) =>
        hints.Any(h => h.HintKind == kind);

    private static void ClearWinners(CascadesMemo memo)
    {
        foreach (var group in memo.Groups)
        {
            group.Winners.Clear();
        }
    }

    private static void ExploreMemo(CascadesMemo memo, CardinalityModelOptions ceOptions)
    {
        for (var pass = 0; pass < 3; pass++)
        {
            var groupCount = memo.Groups.Count;
            var addedAny = false;
            for (var g = 0; g < groupCount; g++)
            {
                var group = memo.Groups[g];
                if (group.ExploredFull)
                {
                    continue;
                }

                var initialCount = group.LogicalExpressions.Count;
                for (var i = 0; i < initialCount; i++)
                {
                    var expr = group.LogicalExpressions[i];
                    if (expr.Kind != MemoExprKind.Join || expr.LogicalOp is not LogJoin join)
                    {
                        continue;
                    }

                    var swappedKind = SwapJoinKind(join.Kind);
                    var swappedPreds = join.Predicates.Select(SwapJoinPredicate).ToList();
                    var swappedJoin = new LogJoin(join.Right, join.Left, swappedKind, swappedPreds);
                    var prevExprCount = group.LogicalExpressions.Count;
                    memo.AddJoinToExistingOrNewGroup(expr.ChildGroupIds[1], expr.ChildGroupIds[0], swappedJoin, group.GroupId);
                    if (group.LogicalExpressions.Count > prevExprCount)
                    {
                        addedAny = true;
                    }

                    if (join.Kind == JoinKind.Inner && group.TableCount <= 5)
                    {
                        var beforeGroups = memo.Groups.Count;
                        var beforeExprs = group.LogicalExpressions.Count;
                        TryApplyJoinAssociativity(memo, group, expr, join, ceOptions);
                        if (memo.Groups.Count > beforeGroups || group.LogicalExpressions.Count > beforeExprs)
                        {
                            addedAny = true;
                        }
                    }
                }

                group.ExploredFull = true;
            }

            if (!addedAny)
            {
                break;
            }
        }
    }

    private static JoinKind SwapJoinKind(JoinKind kind) => kind switch
    {
        JoinKind.LeftOuter => JoinKind.RightOuter,
        JoinKind.RightOuter => JoinKind.LeftOuter,
        JoinKind.LeftSemi => JoinKind.RightSemi,
        JoinKind.RightSemi => JoinKind.LeftSemi,
        JoinKind.LeftAntiSemi => JoinKind.RightAntiSemi,
        JoinKind.RightAntiSemi => JoinKind.LeftAntiSemi,
        _ => kind,
    };

    private static void TryApplyJoinAssociativity(
        CascadesMemo memo,
        MemoGroup parentGroup,
        MemoGroupExpr parentExpr,
        LogJoin parentJoin,
        CardinalityModelOptions ceOptions)
    {
        var leftGroup = memo.GetGroup(parentExpr.ChildGroupIds[0]);
        var rightGroupId = parentExpr.ChildGroupIds[1];
        var rightGroup = memo.GetGroup(rightGroupId);

        foreach (var leftExpr in leftGroup.LogicalExpressions.ToList())
        {
            if (leftExpr.Kind != MemoExprKind.Join || leftExpr.LogicalOp is not LogJoin { Kind: JoinKind.Inner } leftJoin)
            {
                continue;
            }

            var bGroupId = leftExpr.ChildGroupIds[1];
            var aGroupId = leftExpr.ChildGroupIds[0];
            var aGroup = memo.GetGroup(aGroupId);
            var bGroup = memo.GetGroup(bGroupId);

            var bcPreds = new List<JoinPredicate>();
            var acPreds = new List<JoinPredicate>();
            foreach (var p in parentJoin.Predicates)
            {
                var inB = GroupHasColumn(bGroup, p.LeftColumnName);
                var inA = GroupHasColumn(aGroup, p.LeftColumnName);
                if (inB && GroupHasColumn(rightGroup, p.RightColumnName))
                {
                    bcPreds.Add(p);
                }
                else if (inA)
                {
                    acPreds.Add(p);
                }
                else
                {
                    bcPreds.Add(p);
                }
            }

            if (bcPreds.Count == 0)
            {
                continue;
            }

            var bcJoin = new LogJoin(leftJoin.Right, parentJoin.Right, JoinKind.Inner, bcPreds);
            var bcGroupId = memo.CreateOrGetJoinGroup(bGroupId, rightGroupId, bcJoin, ceOptions);
            var outerPreds = acPreds.Count == 0 ? leftJoin.Predicates : [.. leftJoin.Predicates, .. acPreds];
            var reordered = new LogJoin(leftJoin.Left, bcJoin, JoinKind.Inner, outerPreds);
            memo.AddJoinToExistingOrNewGroup(aGroupId, bcGroupId, reordered, parentGroup.GroupId);
        }
    }

    private static bool GroupHasColumn(MemoGroup group, string columnName) =>
        group.Tables.Any(t => t.FindColumn(columnName) is not null);

    private static JoinPredicate SwapJoinPredicate(JoinPredicate predicate)
    {
        var rightCol = predicate.RightColumnName;
        var leftCol = predicate.LeftColumnName;
        var flippedOp = predicate.Operator switch
        {
            ComparisonOperator.LessThan => ComparisonOperator.GreaterThan,
            ComparisonOperator.LessThanOrEqual => ComparisonOperator.GreaterThanOrEqual,
            ComparisonOperator.GreaterThan => ComparisonOperator.LessThan,
            ComparisonOperator.GreaterThanOrEqual => ComparisonOperator.LessThanOrEqual,
            _ => predicate.Operator,
        };
        return new JoinPredicate(rightCol, leftCol, flippedOp);
    }

    private static PhysicalPlanNode? OptimizeGroup(
        CascadesMemo memo,
        int groupId,
        PhysicalProperties required,
        SearchSettings settings,
        CostModelContext baseCtx)
    {
        var group = memo.GetGroup(groupId);
        if (group.Winners.TryGetValue(required, out var cached))
        {
            return cached;
        }

        PhysicalPlanNode? best = null;
        var ctx = settings.EffectiveCostContext(baseCtx);

        foreach (var expr in group.LogicalExpressions)
        {
            var candidates = ImplementExpression(memo, group, expr, required, settings, ctx);
            foreach (var candidate in candidates)
            {
                var satisfied = EnforceRequiredOrder(candidate, required.RequiredOrder, ctx);
                best = PickCheaper(best, satisfied);
            }
        }

        if (best is not null)
        {
            group.Winners[required] = best;
        }

        return best;
    }

    private static List<PhysicalPlanNode> ImplementExpression(
        CascadesMemo memo,
        MemoGroup group,
        MemoGroupExpr expr,
        PhysicalProperties required,
        SearchSettings settings,
        CostModelContext ctx)
    {
        return expr.Kind switch
        {
            MemoExprKind.Get => ImplementGet(group, (LogGet)expr.LogicalOp, required, ctx),
            MemoExprKind.Select => ImplementSelect(memo, group, expr, required, settings, ctx),
            MemoExprKind.Join => ImplementJoin(memo, group, expr, required, settings, ctx),
            MemoExprKind.GroupBy => ImplementGroupBy(memo, group, expr, required, settings, ctx),
            MemoExprKind.Sort => ImplementSort(memo, expr, settings, ctx),
            MemoExprKind.Top => ImplementTop(memo, group, expr, required, settings, ctx),
            MemoExprKind.UnionAll => ImplementUnionAll(memo, group, expr, required, settings, ctx),
            _ => [],
        };
    }

    private static List<PhysicalPlanNode> ImplementGet(
        MemoGroup group,
        LogGet get,
        PhysicalProperties required,
        CostModelContext ctx)
    {
        var results = new List<PhysicalPlanNode>();
        var table = get.Table;
        var totalRows = Math.Max(1.0, group.BaseRows);
        var rowsToRead = required.RowGoal > 0.0 && required.RowGoal < totalRows ? Math.Max(1.0, required.RowGoal) : totalRows;
        var partialScan = rowsToRead < totalRows;
        var totalPages = Math.Max(1.0, table.DataPageCount ?? Math.Ceiling(totalRows / 20.0));
        var avgBytes = group.AverageRowBytes;

        var clustered = table.Indexes.FirstOrDefault(i => i.IsClustered && !i.IsDisabled && !i.IsColumnstore);
        if (clustered is not null)
        {
            var scanCost = OperatorCostModel.CostRangeScanOrSeek(rowsToRead, totalRows, totalPages, isSeek: partialScan, ctx);
            results.Add(new PhysicalPlanNode(
                PhysicalOperatorKind.ClusteredIndexScan,
                $"ClusteredIndexScan({table.QualifiedName}.{clustered.Name})",
                totalRows,
                avgBytes,
                scanCost,
                [],
                new PhysicalPlanMetadata(table, clustered))
            {
                DeliveredOrder = BuildIndexOrder(clustered),
                IsParallel = required.Parallel,
            });
        }
        else
        {
            var scanCost = OperatorCostModel.CostRangeScanOrSeek(rowsToRead, totalRows, totalPages, isSeek: partialScan, ctx);
            results.Add(new PhysicalPlanNode(
                PhysicalOperatorKind.TableScan,
                $"TableScan({table.QualifiedName})",
                totalRows,
                avgBytes,
                scanCost,
                [],
                new PhysicalPlanMetadata(table))
            {
                IsParallel = required.Parallel,
            });
        }

        foreach (var nci in table.Indexes.Where(i =>
            !i.IsClustered && !i.IsDisabled && !i.IsFiltered && !i.IsColumnstore && !i.IsXmlIndex && !i.IsSpatialIndex && !i.IsJsonIndex
            && IndexCovers(table, i, get.RequiredColumns)))
        {
            var nciPages = Math.Max(1.0, nci.PageCount ?? Math.Ceiling(totalPages * 0.4));
            var scanCost = OperatorCostModel.CostRangeScanOrSeek(rowsToRead, totalRows, nciPages, isSeek: partialScan, ctx);
            results.Add(new PhysicalPlanNode(
                PhysicalOperatorKind.IndexScan,
                $"IndexScan({table.QualifiedName}.{nci.Name})",
                totalRows,
                avgBytes,
                scanCost,
                [],
                new PhysicalPlanMetadata(table, nci))
            {
                DeliveredOrder = BuildIndexOrder(nci),
                IsParallel = required.Parallel,
            });
        }

        return results;
    }

    private static List<PhysicalPlanNode> ImplementSelect(
        CascadesMemo memo,
        MemoGroup group,
        MemoGroupExpr expr,
        PhysicalProperties required,
        SearchSettings settings,
        CostModelContext ctx)
    {
        var results = new List<PhysicalPlanNode>();
        var sel = (LogSelect)expr.LogicalOp;
        var childGroup = memo.GetGroup(expr.ChildGroupIds[0]);

        if (childGroup.SingleTable is { } table && sel.Child is LogGet get)
        {
            AddSeekCandidates(table, get, sel.Predicate, group, settings, ctx, results);
            AddOrIndexUnionCandidates(table, get, sel.Predicate, group, settings, ctx, results);
        }

        var childRowGoal = PhysicalProperties.CalculateChildRowGoal(childGroup.EstimatedRows, group.EstimatedRows, required.RowGoal);
        var childPlan = OptimizeGroup(memo, expr.ChildGroupIds[0], new PhysicalProperties([], required.Parallel, childRowGoal), settings, ctx);
        if (childPlan is not null)
        {
            var filterInputRows = childRowGoal > 0.0 ? childRowGoal : childGroup.EstimatedRows;
            var filterCost = OperatorCostModel.CostFilter(childPlan.Cost, filterInputRows, ctx);
            if (childPlan.Kind is PhysicalOperatorKind.TableScan or PhysicalOperatorKind.ClusteredIndexScan or PhysicalOperatorKind.IndexScan)
            {
                results.Add(childPlan with
                {
                    EstimatedRows = group.EstimatedRows,
                    Cost = filterCost,
                    Metadata = childPlan.Details with { Predicate = sel.Predicate },
                });
            }
            else
            {
                results.Add(new PhysicalPlanNode(
                    PhysicalOperatorKind.Filter,
                    "Filter",
                    group.EstimatedRows,
                    group.AverageRowBytes,
                    filterCost,
                    [childPlan],
                    new PhysicalPlanMetadata(group.SingleTable) { Predicate = sel.Predicate })
                {
                    DeliveredOrder = childPlan.DeliveredOrder,
                    IsParallel = required.Parallel,
                });
            }
        }

        return results;
    }

    private static void AddSeekCandidates(
        CatalogTable table,
        LogGet get,
        IFilterPredicate predicate,
        MemoGroup group,
        SearchSettings settings,
        CostModelContext ctx,
        List<PhysicalPlanNode> results)
    {
        var totalRows = Math.Max(1.0, group.BaseRows);
        var filteredRows = Math.Max(1.0, group.EstimatedRows);
        var totalPages = Math.Max(1.0, table.DataPageCount ?? Math.Ceiling(totalRows / 20.0));

        foreach (var index in table.Indexes.Where(i => IsEligibleSeekIndex(i, predicate, table)))
        {
            AddIndexCandidate(
                new SeekLookupArgs(table, index, predicate, group, totalRows, filteredRows, ResolveIndexPages(index, totalPages), totalPages, settings.Parallel),
                get,
                ctx,
                results);
        }
    }

    private static bool IsEligibleSeekIndex(CatalogIndex index, IFilterPredicate predicate, CatalogTable table) =>
        !index.IsDisabled
        && !index.IsColumnstore
        && !index.IsXmlIndex
        && !index.IsSpatialIndex
        && !index.IsJsonIndex
        && (!index.IsFiltered || MatchesFilteredIndex(predicate, index, table));

    private static double ResolveIndexPages(CatalogIndex index, double totalPages)
    {
        var fallback = index.IsFiltered ? Math.Ceiling(totalPages * 0.1) : totalPages;
        return Math.Max(1.0, index.PageCount ?? fallback);
    }

    private static void AddIndexCandidate(
        SeekLookupArgs args,
        LogGet get,
        CostModelContext ctx,
        List<PhysicalPlanNode> results)
    {
        var index = args.Index;
        var table = args.Table;
        var isSargable = IsSargableOnLeadingKey(args.Predicate, index);
        if (!isSargable)
        {
            if (index.IsFiltered && IndexCovers(table, index, get.RequiredColumns))
            {
                var scanCost = OperatorCostModel.CostRangeScanOrSeek(args.FilteredRows, args.TotalRows, args.IndexPages, isSeek: false, ctx);
                results.Add(new PhysicalPlanNode(
                    PhysicalOperatorKind.IndexScan,
                    $"IndexScan({table.QualifiedName}.{index.Name})",
                    args.FilteredRows,
                    args.Group.AverageRowBytes,
                    scanCost,
                    [],
                    new PhysicalPlanMetadata(table, index) { Predicate = args.Predicate })
                {
                    DeliveredOrder = BuildIndexOrder(index),
                    IsParallel = args.Parallel,
                });
            }

            return;
        }

        if (index.IsClustered || IndexCovers(table, index, get.RequiredColumns))
        {
            var kind = index.IsClustered ? PhysicalOperatorKind.ClusteredIndexSeek : PhysicalOperatorKind.IndexSeek;
            var prefix = index.IsClustered ? "ClusteredIndexSeek" : "IndexSeek";
            var seekCost = OperatorCostModel.CostRangeScanOrSeek(args.FilteredRows, args.TotalRows, args.IndexPages, isSeek: true, ctx);
            results.Add(new PhysicalPlanNode(
                kind,
                $"{prefix}({table.QualifiedName}.{index.Name})",
                args.FilteredRows,
                args.Group.AverageRowBytes,
                seekCost,
                [],
                new PhysicalPlanMetadata(table, index) { IsSeek = true, Predicate = args.Predicate })
            {
                DeliveredOrder = BuildIndexOrder(index),
                IsParallel = args.Parallel,
            });
            return;
        }

        results.Add(BuildIndexSeekWithKeyLookupCore(args, ctx));
    }

    private static void AddOrIndexUnionCandidates(
        CatalogTable table,
        LogGet get,
        IFilterPredicate predicate,
        MemoGroup group,
        SearchSettings settings,
        CostModelContext ctx,
        List<PhysicalPlanNode> results)
    {
        if (predicate is not OrFilterPredicate)
        {
            return;
        }

        var arms = FlattenOrArms(predicate);
        var armCount = arms.Count;
        if (armCount < 2)
        {
            return;
        }

        var armLimit = (settings.CeOptions.EffectiveCompatibilityLevel >= 160 || settings.CeOptions.QueryOptimizerHotfixesEnabled)
            ? 100
            : 64;
        var totalRows = Math.Max(1.0, group.BaseRows);
        if (armCount > armLimit || totalRows < 10.0 * armCount)
        {
            return;
        }

        var otherArmCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var arm in arms)
        {
            CollectPredicateColumns(arm, otherArmCols);
        }

        var armPlans = new List<PhysicalPlanNode>(armCount);
        foreach (var arm in arms)
        {
            var armOwnCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            CollectPredicateColumns(arm, armOwnCols);
            var armRequiredCols = get.RequiredColumns
                .Where(c => armOwnCols.Contains(c) || !otherArmCols.Contains(c))
                .ToList();
            var armGet = get with { RequiredColumns = armRequiredCols };
            var armRows = Math.Max(1.0, FilterCardinalityEstimator.EstimateRows(table, arm, settings.CeOptions));
            var armCandidates = new List<PhysicalPlanNode>();
            var armGroup = new MemoGroup(0, 1, group.BaseRows, armRows, group.AverageRowBytes, table, group.TableAliases);
            AddSeekCandidates(table, armGet, arm, armGroup, settings, ctx, armCandidates);
            var bestArm = armCandidates.OrderBy(p => p.Cost.SubtreeCost).FirstOrDefault();
            if (bestArm is null)
            {
                return;
            }

            armPlans.Add(bestArm);
        }

        var filteredRows = Math.Max(1.0, group.EstimatedRows);
        var dop = Math.Max(1, ctx.EffectiveDop);
        var concatCpu = (filteredRows * CostConstants.TopCpuPerRow) / dop;
        var dedupCost = otherArmCols.Count >= 2
            ? OperatorCostModel.CostStreamAggregate(OperatorCost.Zero, Math.Max(filteredRows, armPlans.Sum(a => a.EstimatedRows)), filteredRows, false, ctx)
            : OperatorCost.Zero;
        var totalIo = armPlans.Sum(a => a.Cost.IoCost) + dedupCost.IoCost;
        var totalCpu = armPlans.Sum(a => a.Cost.CpuCost) + concatCpu + dedupCost.CpuCost;
        var totalSubtree = armPlans.Sum(a => a.Cost.SubtreeCost) + concatCpu + dedupCost.SubtreeCost;
        var maxGrant = Math.Max(armPlans.Max(a => a.Cost.MemoryGrantKb), dedupCost.MemoryGrantKb);
        var totalSpill = armPlans.Sum(a => a.Cost.SpillIoCost) + dedupCost.SpillIoCost;

        results.Add(new PhysicalPlanNode(
            PhysicalOperatorKind.Concatenation,
            "Concatenation",
            filteredRows,
            group.AverageRowBytes,
            new OperatorCost(totalIo, totalCpu, totalSubtree, maxGrant, totalSpill),
            armPlans,
            new PhysicalPlanMetadata(table) { Predicate = predicate })
        {
            IsParallel = settings.Parallel,
        });
    }

    private static void CollectPredicateColumns(IFilterPredicate predicate, HashSet<string> columns)
    {
        switch (predicate)
        {
            case ColumnComparisonPredicate cmp:
                columns.Add(cmp.ColumnName);
                break;
            case ColumnBetweenPredicate btw:
                columns.Add(btw.ColumnName);
                break;
            case ColumnInListPredicate inList:
                columns.Add(inList.ColumnName);
                break;
            case ColumnNullPredicate nullPred:
                columns.Add(nullPred.ColumnName);
                break;
            case ColumnLikePredicate likePred:
                columns.Add(likePred.ColumnName);
                break;
            case AndFilterPredicate andPred:
                foreach (var child in andPred.Children)
                {
                    CollectPredicateColumns(child, columns);
                }
                break;
            case OrFilterPredicate orPred:
                foreach (var child in orPred.Children)
                {
                    CollectPredicateColumns(child, columns);
                }
                break;
        }
    }

    private static List<IFilterPredicate> FlattenOrArms(IFilterPredicate predicate)
    {
        var arms = new List<IFilterPredicate>();
        void Collect(IFilterPredicate p)
        {
            if (p is OrFilterPredicate orPred)
            {
                foreach (var child in orPred.Children)
                {
                    Collect(child);
                }
            }
            else
            {
                arms.Add(p);
            }
        }

        Collect(predicate);
        return arms;
    }

    private static List<IFilterPredicate> FlattenAndConjuncts(IFilterPredicate predicate)
    {
        var conjuncts = new List<IFilterPredicate>();
        void Collect(IFilterPredicate p)
        {
            if (p is AndFilterPredicate andPred)
            {
                foreach (var child in andPred.Children)
                {
                    Collect(child);
                }
            }
            else
            {
                conjuncts.Add(p);
            }
        }

        Collect(predicate);
        return conjuncts;
    }

    private static bool MatchesFilteredIndex(IFilterPredicate queryPredicate, CatalogIndex index, CatalogTable table)
    {
        if (string.IsNullOrWhiteSpace(index.FilterDefinition))
        {
            return false;
        }

        var filterPred = QueryToLogicalTreeBuilder.ParseFilterDefinition(index.FilterDefinition, table);
        if (filterPred is null)
        {
            return false;
        }

        var requiredConjuncts = FlattenAndConjuncts(filterPred);
        var queryConjuncts = FlattenAndConjuncts(queryPredicate);

        return requiredConjuncts.All(req => queryConjuncts.Any(q => ConjunctSubsumes(q, req)));
    }

    private static bool ConjunctSubsumes(IFilterPredicate queryConjunct, IFilterPredicate requiredConjunct)
    {
        return requiredConjunct switch
        {
            ColumnComparisonPredicate { IsUnknownVariable: false, ConstantValue: not null } reqCmp =>
                ComparisonSubsumedBy(queryConjunct, reqCmp),
            ColumnNullPredicate reqNull when queryConjunct is ColumnNullPredicate qNull
                && string.Equals(qNull.ColumnName, reqNull.ColumnName, StringComparison.OrdinalIgnoreCase)
                => qNull.IsNotNull == reqNull.IsNotNull,
            ColumnNullPredicate { IsNotNull: true } reqNotNull => queryConjunct switch
            {
                ColumnComparisonPredicate qCmp => string.Equals(qCmp.ColumnName, reqNotNull.ColumnName, StringComparison.OrdinalIgnoreCase),
                ColumnBetweenPredicate qBtw => string.Equals(qBtw.ColumnName, reqNotNull.ColumnName, StringComparison.OrdinalIgnoreCase),
                ColumnInListPredicate qIn => string.Equals(qIn.ColumnName, reqNotNull.ColumnName, StringComparison.OrdinalIgnoreCase) && qIn.Values.All(v => v is not null),
                ColumnLikePredicate qLike => string.Equals(qLike.ColumnName, reqNotNull.ColumnName, StringComparison.OrdinalIgnoreCase),
                _ => false,
            },
            _ => false,
        };
    }

    private static bool ComparisonSubsumedBy(IFilterPredicate queryConjunct, ColumnComparisonPredicate reqCmp)
    {
        if (queryConjunct is ColumnComparisonPredicate { IsUnknownVariable: false, ConstantValue: not null } qCmp
            && string.Equals(qCmp.ColumnName, reqCmp.ColumnName, StringComparison.OrdinalIgnoreCase))
        {
            var cmp = HistogramEvaluator.CompareKeys(qCmp.ConstantValue, reqCmp.ConstantValue);
            return reqCmp.Operator switch
            {
                ComparisonOperator.Equal => qCmp.Operator == ComparisonOperator.Equal && cmp == 0,
                ComparisonOperator.NotEqual => (qCmp.Operator == ComparisonOperator.NotEqual && cmp == 0)
                    || (qCmp.Operator == ComparisonOperator.Equal && cmp != 0)
                    || (qCmp.Operator == ComparisonOperator.GreaterThan && cmp >= 0)
                    || (qCmp.Operator == ComparisonOperator.GreaterThanOrEqual && cmp > 0)
                    || (qCmp.Operator == ComparisonOperator.LessThan && cmp <= 0)
                    || (qCmp.Operator == ComparisonOperator.LessThanOrEqual && cmp < 0),
                ComparisonOperator.GreaterThan => (qCmp.Operator is ComparisonOperator.Equal or ComparisonOperator.GreaterThanOrEqual && cmp > 0)
                    || (qCmp.Operator == ComparisonOperator.GreaterThan && cmp >= 0),
                ComparisonOperator.GreaterThanOrEqual => (qCmp.Operator is ComparisonOperator.Equal or ComparisonOperator.GreaterThan or ComparisonOperator.GreaterThanOrEqual && cmp >= 0),
                ComparisonOperator.LessThan => (qCmp.Operator is ComparisonOperator.Equal or ComparisonOperator.LessThanOrEqual && cmp < 0)
                    || (qCmp.Operator == ComparisonOperator.LessThan && cmp <= 0),
                ComparisonOperator.LessThanOrEqual => (qCmp.Operator is ComparisonOperator.Equal or ComparisonOperator.LessThan or ComparisonOperator.LessThanOrEqual && cmp <= 0),
                _ => false,
            };
        }

        if (queryConjunct is ColumnBetweenPredicate { IsUnknownVariable: false, LowValue: not null, HighValue: not null } qBtw
            && string.Equals(qBtw.ColumnName, reqCmp.ColumnName, StringComparison.OrdinalIgnoreCase))
        {
            var cmpLow = HistogramEvaluator.CompareKeys(qBtw.LowValue, reqCmp.ConstantValue);
            var cmpHigh = HistogramEvaluator.CompareKeys(qBtw.HighValue, reqCmp.ConstantValue);
            return reqCmp.Operator switch
            {
                ComparisonOperator.GreaterThan => cmpLow > 0 || (cmpLow == 0 && !qBtw.LowInclusive),
                ComparisonOperator.GreaterThanOrEqual => cmpLow >= 0,
                ComparisonOperator.LessThan => cmpHigh < 0 || (cmpHigh == 0 && !qBtw.HighInclusive),
                ComparisonOperator.LessThanOrEqual => cmpHigh <= 0,
                ComparisonOperator.NotEqual => cmpLow > 0 || cmpHigh < 0,
                _ => false,
            };
        }

        if (queryConjunct is ColumnInListPredicate { HasUnknownVariables: false, Values.Count: > 0 } qIn
            && string.Equals(qIn.ColumnName, reqCmp.ColumnName, StringComparison.OrdinalIgnoreCase))
        {
            return qIn.Values.All(v => v is not null
                && ComparisonSubsumedBy(new ColumnComparisonPredicate(qIn.ColumnName, ComparisonOperator.Equal, v), reqCmp));
        }

        return false;
    }

    private readonly record struct SeekLookupArgs(
        CatalogTable Table,
        CatalogIndex Index,
        IFilterPredicate Predicate,
        MemoGroup Group,
        double TotalRows,
        double FilteredRows,
        double IndexPages,
        double TablePages,
        bool Parallel);

    private static PhysicalPlanNode BuildIndexSeekWithKeyLookupCore(SeekLookupArgs args, CostModelContext ctx)
    {
        var seekCost = OperatorCostModel.CostRangeScanOrSeek(args.FilteredRows, args.TotalRows, args.IndexPages, isSeek: true, ctx);
        var seekNode = new PhysicalPlanNode(
            PhysicalOperatorKind.IndexSeek,
            $"IndexSeek({args.Table.QualifiedName}.{args.Index.Name})",
            args.FilteredRows,
            args.Group.AverageRowBytes,
            seekCost,
            [],
            new PhysicalPlanMetadata(args.Table, args.Index) { IsSeek = true, Predicate = args.Predicate })
        {
            DeliveredOrder = BuildIndexOrder(args.Index),
            IsParallel = args.Parallel,
        };

        var lookupCost = OperatorCostModel.CostKeyOrRidLookup(args.FilteredRows, args.TablePages, isOrdered: false, ctx);
        var lookupNode = new PhysicalPlanNode(
            PhysicalOperatorKind.KeyLookup,
            $"KeyLookup({args.Table.QualifiedName})",
            args.FilteredRows,
            args.Group.AverageRowBytes,
            lookupCost,
            [],
            new PhysicalPlanMetadata(args.Table))
        {
            IsParallel = args.Parallel,
        };

        var nlCost = OperatorCostModel.CostNestedLoopsJoin(
            new JoinChildInput(seekCost, args.FilteredRows, args.Group.AverageRowBytes),
            new OperatorCost(CostConstants.RandomReadIo, CostConstants.RangeCpuStartup + CostConstants.RangeCpuPerRow, CostConstants.RandomReadIo + CostConstants.RangeCpuStartup + CostConstants.RangeCpuPerRow),
            ctx,
            new NestedLoopsOptions(InnerRebindIoFactor: 1.0, IsCorrelated: true, DistinctOuterKeys: args.FilteredRows));

        var totalNlCost = new OperatorCost(
            seekCost.IoCost + lookupCost.IoCost,
            nlCost.LocalCost + seekCost.CpuCost + lookupCost.CpuCost,
            seekCost.SubtreeCost + lookupCost.SubtreeCost + nlCost.LocalCost);

        return new PhysicalPlanNode(
            PhysicalOperatorKind.NestedLoopsJoin,
            $"NestedLoopsJoin(IndexSeek({args.Table.QualifiedName}.{args.Index.Name}), KeyLookup({args.Table.QualifiedName}))",
            args.FilteredRows,
            args.Group.AverageRowBytes,
            totalNlCost,
            [seekNode, lookupNode],
            new PhysicalPlanMetadata(args.Table, JoinKind: JoinKind.Inner))
        {
            DeliveredOrder = seekNode.DeliveredOrder,
            IsParallel = args.Parallel,
        };
    }

    private static List<PhysicalPlanNode> ImplementJoin(
        CascadesMemo memo,
        MemoGroup group,
        MemoGroupExpr expr,
        PhysicalProperties required,
        SearchSettings settings,
        CostModelContext ctx)
    {
        var results = new List<PhysicalPlanNode>();
        var join = (LogJoin)expr.LogicalOp;
        var leftGroupId = expr.ChildGroupIds[0];
        var rightGroupId = expr.ChildGroupIds[1];
        var leftGroup = memo.GetGroup(leftGroupId);
        var rightGroup = memo.GetGroup(rightGroupId);

        var anyChildProps = new PhysicalProperties([], required.Parallel);
        var leftPlan = OptimizeGroup(memo, leftGroupId, anyChildProps, settings, ctx);
        var rightPlan = OptimizeGroup(memo, rightGroupId, anyChildProps, settings, ctx);
        if (leftPlan is null || rightPlan is null)
        {
            return results;
        }

        var allowAll = !settings.JoinHints.HasAny;
        var eqPreds = join.Predicates.Where(p => p.Operator == ComparisonOperator.Equal).ToList();
        var args = new JoinImplementArgs(group, join, leftGroupId, rightGroupId, leftGroup, rightGroup, leftPlan, rightPlan, eqPreds, required, settings);

        var nlSupported = join.Kind is JoinKind.Inner or JoinKind.LeftOuter or JoinKind.LeftSemi or JoinKind.LeftAntiSemi;
        if (nlSupported && (allowAll || settings.JoinHints.ForceLoop))
        {
            var outerGoal = PhysicalProperties.CalculateChildRowGoal(leftGroup.EstimatedRows, group.EstimatedRows, required.RowGoal);
            var nlLeftPlan = outerGoal > 0.0
                ? OptimizeGroup(memo, leftGroupId, new PhysicalProperties([], required.Parallel, outerGoal), settings, ctx) ?? leftPlan
                : leftPlan;
            var nlArgs = args with { LeftPlan = nlLeftPlan };
            AddNestedLoopsCandidates(nlArgs, outerGoal, ctx, results);
        }

        if (eqPreds.Count > 0 && (allowAll || settings.JoinHints.ForceHash))
        {
            var probeGoal = PhysicalProperties.CalculateChildRowGoal(rightGroup.EstimatedRows, group.EstimatedRows, required.RowGoal);
            var hashRightPlan = probeGoal > 0.0
                ? OptimizeGroup(memo, rightGroupId, new PhysicalProperties([], required.Parallel, probeGoal), settings, ctx) ?? rightPlan
                : rightPlan;
            results.Add(BuildHashJoinCandidate(args with { RightPlan = hashRightPlan }, probeGoal, ctx));
        }

        if (eqPreds.Count > 0 && settings.AllowMergeJoin && (allowAll || settings.JoinHints.ForceMerge))
        {
            AddMergeJoinCandidate(memo, args, ctx, results);
        }

        return results;
    }

    private readonly record struct JoinImplementArgs(
        MemoGroup Group,
        LogJoin Join,
        int LeftGroupId,
        int RightGroupId,
        MemoGroup LeftGroup,
        MemoGroup RightGroup,
        PhysicalPlanNode LeftPlan,
        PhysicalPlanNode RightPlan,
        List<JoinPredicate> EqPreds,
        PhysicalProperties Required,
        SearchSettings Settings);

    private static void AddNestedLoopsCandidates(
        JoinImplementArgs args,
        double outerRowGoal,
        CostModelContext ctx,
        List<PhysicalPlanNode> results)
    {
        var effectiveOuterRows = outerRowGoal > 0.0 ? outerRowGoal : args.LeftGroup.EstimatedRows;
        var nlCost = OperatorCostModel.CostNestedLoopsJoin(
            new JoinChildInput(args.LeftPlan.Cost, effectiveOuterRows, args.LeftGroup.AverageRowBytes),
            args.RightPlan.Cost,
            ctx,
            new NestedLoopsOptions(
                InnerRebindIoFactor: 0.5,
                InnerRewindIoFactor: 0.0,
                IsCorrelated: args.Join.Predicates.Count > 0,
                DistinctOuterKeys: Math.Max(1.0, effectiveOuterRows * 0.5)));

        results.Add(new PhysicalPlanNode(
            PhysicalOperatorKind.NestedLoopsJoin,
            "NestedLoopsJoin",
            args.Group.EstimatedRows,
            args.Group.AverageRowBytes,
            nlCost,
            [args.LeftPlan, args.RightPlan],
            new PhysicalPlanMetadata(JoinKind: args.Join.Kind) { JoinPredicates = args.Join.Predicates })
        {
            DeliveredOrder = args.LeftPlan.DeliveredOrder,
            IsParallel = args.Required.Parallel,
        });

        if (args.EqPreds.Count > 0
            && args.RightGroup.SingleTable is { } rightTable
            && args.Join.Kind is JoinKind.Inner or JoinKind.LeftOuter or JoinKind.LeftSemi or JoinKind.LeftAntiSemi)
        {
            AddCorrelatedIndexSeekJoinCandidates(
                new CorrelatedJoinArgs(args.LeftPlan, args.LeftGroup, rightTable, args.RightGroup, args.Group, args.Join, args.EqPreds, args.Required.Parallel, effectiveOuterRows),
                ctx,
                results);
        }
    }

    private static PhysicalPlanNode BuildHashJoinCandidate(
        JoinImplementArgs args,
        double probeRowGoal,
        CostModelContext ctx)
    {
        var effectiveProbeRows = probeRowGoal > 0.0 ? probeRowGoal : args.RightGroup.EstimatedRows;
        var effectiveOutRows = args.Required.RowGoal > 0.0 && args.Required.RowGoal < args.Group.EstimatedRows
            ? args.Required.RowGoal
            : args.Group.EstimatedRows;
        var useBatch = ctx.BatchModeEnabled && Math.Max(args.LeftGroup.EstimatedRows, effectiveProbeRows) >= CostConstants.BatchModeRowstoreThreshold;
        var hashCost = OperatorCostModel.CostHashJoin(
            new JoinChildInput(args.LeftPlan.Cost, args.LeftGroup.EstimatedRows, args.LeftGroup.AverageRowBytes),
            new JoinChildInput(args.RightPlan.Cost, effectiveProbeRows, args.RightGroup.AverageRowBytes),
            effectiveOutRows,
            ctx,
            new HashJoinOptions(HashKeyColumns: args.EqPreds.Count, IsFullOuter: args.Join.Kind == JoinKind.FullOuter, BatchMode: useBatch));

        return new PhysicalPlanNode(
            PhysicalOperatorKind.HashJoin,
            "HashJoin",
            args.Group.EstimatedRows,
            args.Group.AverageRowBytes,
            hashCost,
            [args.LeftPlan, args.RightPlan],
            new PhysicalPlanMetadata(JoinKind: args.Join.Kind, KeyColumnCount: args.EqPreds.Count)
            {
                CompiledMemoryGrantKb = hashCost.MemoryGrantKb,
                JoinPredicates = args.Join.Predicates,
            })
        {
            IsParallel = args.Required.Parallel,
            IsBatchMode = useBatch,
        };
    }

    private static void AddMergeJoinCandidate(
        CascadesMemo memo,
        JoinImplementArgs args,
        CostModelContext ctx,
        List<PhysicalPlanNode> results)
    {
        var leftKeys = args.EqPreds.Select(p => new SortKey(p.LeftColumnName)).ToList();
        var rightKeys = args.EqPreds.Select(p => new SortKey(p.RightColumnName)).ToList();
        var sortedLeft = OptimizeGroup(memo, args.LeftGroupId, new PhysicalProperties(leftKeys, args.Required.Parallel), args.Settings, ctx);
        var sortedRight = OptimizeGroup(memo, args.RightGroupId, new PhysicalProperties(rightKeys, args.Required.Parallel), args.Settings, ctx);
        if (sortedLeft is null || sortedRight is null)
        {
            return;
        }

        var leftCols = args.EqPreds.Select(p => p.LeftColumnName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var rightCols = args.EqPreds.Select(p => p.RightColumnName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var isManyToMany = !IsJoinKeyUnique(args.LeftGroup, leftCols) && !IsJoinKeyUnique(args.RightGroup, rightCols);
        var distinctGroups = Math.Max(1.0, Math.Min(args.LeftGroup.EstimatedRows, args.RightGroup.EstimatedRows) * 0.5);

        var mergeCost = OperatorCostModel.CostMergeJoin(
            new JoinChildInput(sortedLeft.Cost, args.LeftGroup.EstimatedRows, args.LeftGroup.AverageRowBytes),
            new JoinChildInput(sortedRight.Cost, args.RightGroup.EstimatedRows, args.RightGroup.AverageRowBytes),
            args.Group.EstimatedRows,
            ctx,
            new MergeJoinOptions(IsManyToMany: isManyToMany, DistinctGroups: distinctGroups, IsFullOuter: args.Join.Kind == JoinKind.FullOuter));

        results.Add(new PhysicalPlanNode(
            PhysicalOperatorKind.MergeJoin,
            "MergeJoin",
            args.Group.EstimatedRows,
            args.Group.AverageRowBytes,
            mergeCost,
            [sortedLeft, sortedRight],
            new PhysicalPlanMetadata(JoinKind: args.Join.Kind, KeyColumnCount: args.EqPreds.Count)
            {
                IsManyToMany = isManyToMany,
                JoinPredicates = args.Join.Predicates,
            })
        {
            DeliveredOrder = leftKeys,
            IsParallel = args.Required.Parallel,
        });
    }

    private static bool IsJoinKeyUnique(MemoGroup group, HashSet<string> joinColumns) =>
        group.SingleTable is { } table
        && table.Indexes.Any(i =>
            i.IsUnique
            && !i.IsDisabled
            && !i.IsFiltered
            && i.KeyColumns.Count > 0
            && i.KeyColumns.All(joinColumns.Contains));

    private readonly record struct CorrelatedJoinArgs(
        PhysicalPlanNode LeftPlan,
        MemoGroup LeftGroup,
        CatalogTable RightTable,
        MemoGroup RightGroup,
        MemoGroup ParentGroup,
        LogJoin Join,
        IReadOnlyList<JoinPredicate> EqPreds,
        bool Parallel,
        double EffectiveOuterRows);

    private static void AddCorrelatedIndexSeekJoinCandidates(
        CorrelatedJoinArgs args,
        CostModelContext ctx,
        List<PhysicalPlanNode> results)
    {
        var rightBaseRows = Math.Max(1.0, args.RightGroup.BaseRows);
        var rightTablePages = Math.Max(1.0, args.RightTable.DataPageCount ?? Math.Ceiling(rightBaseRows / 20.0));
        var leadingCol = args.EqPreds[0].RightColumnName;

        foreach (var index in args.RightTable.Indexes.Where(i =>
            !i.IsDisabled && !i.IsFiltered && !i.IsColumnstore && !i.IsXmlIndex && !i.IsSpatialIndex && !i.IsJsonIndex
            && i.KeyColumns.Count > 0
            && string.Equals(i.KeyColumns[0], leadingCol, StringComparison.OrdinalIgnoreCase)))
        {
            var stat = HistogramEvaluator.FindLeadingColumnStatistics(args.RightTable, leadingCol);
            double distinctRight;
            if (index.IsUnique && index.KeyColumns.Count == 1)
            {
                distinctRight = rightBaseRows;
            }
            else if (stat is not null)
            {
                distinctRight = HistogramEvaluator.DistinctCount(stat, rightBaseRows);
            }
            else
            {
                distinctRight = Math.Max(1.0, Math.Sqrt(rightBaseRows));
            }
            var rowsPerExec = Math.Max(1.0, rightBaseRows / Math.Max(1.0, distinctRight));
            var idxPages = Math.Max(1.0, index.PageCount ?? rightTablePages);

            var rightRequiredCols = args.RightGroup.LogicalExpressions
                .Select(e => e.LogicalOp)
                .OfType<LogGet>()
                .Select(g => g.RequiredColumns)
                .FirstOrDefault() ?? [];
            var isCovering = index.IsClustered || IndexCovers(args.RightTable, index, rightRequiredCols);

            var singleSeekCost = OperatorCostModel.CostRangeScanOrSeek(rowsPerExec, rightBaseRows, idxPages, isSeek: true, ctx);
            var seekKind = index.IsClustered ? PhysicalOperatorKind.ClusteredIndexSeek : PhysicalOperatorKind.IndexSeek;
            var seekPrefix = index.IsClustered ? "ClusteredIndexSeek" : "IndexSeek";

            var innerNode = new PhysicalPlanNode(
                seekKind,
                $"{seekPrefix}({args.RightTable.QualifiedName}.{index.Name})",
                rowsPerExec,
                args.RightGroup.AverageRowBytes,
                singleSeekCost,
                [],
                new PhysicalPlanMetadata(args.RightTable, index) { IsSeek = true })
            {
                DeliveredOrder = BuildIndexOrder(index),
                IsParallel = args.Parallel,
            };

            var innerSingleExecCost = singleSeekCost;
            if (!isCovering)
            {
                var lookupCost = OperatorCostModel.CostKeyOrRidLookup(rowsPerExec, rightTablePages, isOrdered: false, ctx);
                innerSingleExecCost = new OperatorCost(
                    singleSeekCost.IoCost + lookupCost.IoCost,
                    singleSeekCost.CpuCost + lookupCost.CpuCost,
                    singleSeekCost.SubtreeCost + lookupCost.SubtreeCost,
                    Math.Max(singleSeekCost.MemoryGrantKb, lookupCost.MemoryGrantKb),
                    singleSeekCost.SpillIoCost + lookupCost.SpillIoCost);
                innerNode = new PhysicalPlanNode(
                    PhysicalOperatorKind.KeyLookup,
                    $"KeyLookup({args.RightTable.QualifiedName})",
                    rowsPerExec,
                    args.RightGroup.AverageRowBytes,
                    innerSingleExecCost,
                    [innerNode],
                    new PhysicalPlanMetadata(args.RightTable, index))
                {
                    DeliveredOrder = innerNode.DeliveredOrder,
                    IsParallel = args.Parallel,
                };
            }

            var outerRows = Math.Max(1.0, args.EffectiveOuterRows);
            var distinctOuter = Math.Min(outerRows, distinctRight);
            var physIoFactor = OperatorCostModel.ComputePhysicalIOs(outerRows, distinctOuter, idxPages, CostConstants.MaxCachedPages, isOrdered: false) / outerRows;

            var nlCost = OperatorCostModel.CostNestedLoopsJoin(
                new JoinChildInput(args.LeftPlan.Cost, outerRows, args.LeftGroup.AverageRowBytes),
                innerSingleExecCost,
                ctx,
                new NestedLoopsOptions(
                    InnerRebindIoFactor: physIoFactor,
                    InnerRewindIoFactor: 0.0,
                    IsCorrelated: true,
                    DistinctOuterKeys: distinctOuter,
                    InnerRowsPerExecution: rowsPerExec));

            results.Add(new PhysicalPlanNode(
                PhysicalOperatorKind.NestedLoopsJoin,
                $"NestedLoopsJoin({seekPrefix}({args.RightTable.QualifiedName}.{index.Name}))",
                args.ParentGroup.EstimatedRows,
                args.ParentGroup.AverageRowBytes,
                nlCost,
                [args.LeftPlan, innerNode],
                new PhysicalPlanMetadata(JoinKind: args.Join.Kind) { JoinPredicates = args.Join.Predicates })
            {
                DeliveredOrder = args.LeftPlan.DeliveredOrder,
                IsParallel = args.Parallel,
            });
        }
    }

    private static List<PhysicalPlanNode> ImplementGroupBy(
        CascadesMemo memo,
        MemoGroup group,
        MemoGroupExpr expr,
        PhysicalProperties required,
        SearchSettings settings,
        CostModelContext ctx)
    {
        var results = new List<PhysicalPlanNode>();
        var gb = (LogGroupBy)expr.LogicalOp;
        var childId = expr.ChildGroupIds[0];
        var childGroup = memo.GetGroup(childId);

        var orderKeys = gb.GroupByColumns.Select(c => new SortKey(c)).ToList();
        var sortedChild = OptimizeGroup(memo, childId, new PhysicalProperties(orderKeys, required.Parallel), settings, ctx);
        if (sortedChild is not null)
        {
            var streamCost = OperatorCostModel.CostStreamAggregate(
                sortedChild.Cost, childGroup.EstimatedRows, group.EstimatedRows, gb.HasAggregateExpressions, ctx);
            results.Add(new PhysicalPlanNode(
                PhysicalOperatorKind.StreamAggregate,
                "StreamAggregate",
                group.EstimatedRows,
                group.AverageRowBytes,
                streamCost,
                [sortedChild],
                new PhysicalPlanMetadata(HasAggregateExpressions: gb.HasAggregateExpressions)
                {
                    GroupByColumns = gb.GroupByColumns,
                })
            {
                DeliveredOrder = orderKeys,
                IsParallel = required.Parallel,
            });
        }

        if (gb.GroupByColumns.Count > 0)
        {
            var anyChild = OptimizeGroup(memo, childId, new PhysicalProperties([], required.Parallel), settings, ctx);
            if (anyChild is not null)
            {
                var useBatch = ctx.BatchModeEnabled && childGroup.EstimatedRows >= CostConstants.BatchModeRowstoreThreshold;
                var hashCost = OperatorCostModel.CostHashAggregate(
                    anyChild.Cost,
                    childGroup.EstimatedRows,
                    group.EstimatedRows,
                    ctx,
                    new HashAggregateOptions(group.AverageRowBytes, gb.GroupByColumns.Count, gb.HasAggregateExpressions, BatchMode: useBatch));

                results.Add(new PhysicalPlanNode(
                    PhysicalOperatorKind.HashAggregate,
                    "HashAggregate",
                    group.EstimatedRows,
                    group.AverageRowBytes,
                    hashCost,
                    [anyChild],
                    new PhysicalPlanMetadata(KeyColumnCount: gb.GroupByColumns.Count, HasAggregateExpressions: gb.HasAggregateExpressions)
                    {
                        CompiledMemoryGrantKb = hashCost.MemoryGrantKb,
                        GroupByColumns = gb.GroupByColumns,
                    })
                {
                    IsParallel = required.Parallel,
                    IsBatchMode = useBatch,
                });
            }
        }

        return results;
    }

    private static List<PhysicalPlanNode> ImplementUnionAll(
        CascadesMemo memo,
        MemoGroup group,
        MemoGroupExpr expr,
        PhysicalProperties required,
        SearchSettings settings,
        CostModelContext ctx)
    {
        var anyChildProps = new PhysicalProperties([], required.Parallel);
        var leftPlan = OptimizeGroup(memo, expr.ChildGroupIds[0], anyChildProps, settings, ctx);
        var rightPlan = OptimizeGroup(memo, expr.ChildGroupIds[1], anyChildProps, settings, ctx);
        if (leftPlan is null || rightPlan is null)
        {
            return [];
        }

        var dop = Math.Max(1, ctx.EffectiveDop);
        var cpu = (Math.Max(1.0, group.EstimatedRows) * CostConstants.TopCpuPerRow) / dop;
        var cost = new OperatorCost(
            0.0,
            cpu,
            leftPlan.Cost.SubtreeCost + rightPlan.Cost.SubtreeCost + cpu,
            Math.Max(leftPlan.Cost.MemoryGrantKb, rightPlan.Cost.MemoryGrantKb),
            leftPlan.Cost.SpillIoCost + rightPlan.Cost.SpillIoCost);

        return
        [
            new PhysicalPlanNode(
                PhysicalOperatorKind.Concatenation,
                "Concatenation",
                group.EstimatedRows,
                group.AverageRowBytes,
                cost,
                [leftPlan, rightPlan])
            {
                IsParallel = required.Parallel,
            },
        ];
    }

    private static List<PhysicalPlanNode> ImplementSort(
        CascadesMemo memo,
        MemoGroupExpr expr,
        SearchSettings settings,
        CostModelContext ctx)
    {
        var sort = (LogSort)expr.LogicalOp;
        var sorted = OptimizeGroup(memo, expr.ChildGroupIds[0], new PhysicalProperties(sort.OrderBy, settings.Parallel), settings, ctx);
        return sorted is null ? [] : [sorted];
    }

    private static List<PhysicalPlanNode> ImplementTop(
        CascadesMemo memo,
        MemoGroup group,
        MemoGroupExpr expr,
        PhysicalProperties required,
        SearchSettings settings,
        CostModelContext ctx)
    {
        var top = (LogTop)expr.LogicalOp;
        var childId = expr.ChildGroupIds[0];
        var childGroup = memo.GetGroup(childId);
        var topRowGoal = !settings.DisableRowGoal && top.ConstantCount is > 0
            ? top.ConstantCount.Value + (top.Offset ?? 0L)
            : 0.0;
        var effectiveGoal = topRowGoal > 0.0 && topRowGoal < childGroup.EstimatedRows ? topRowGoal : 0.0;
        var childPlan = OptimizeGroup(memo, childId, new PhysicalProperties([], required.Parallel, effectiveGoal), settings, ctx);
        if (childPlan is null)
        {
            return [];
        }

        if (childPlan.Kind == PhysicalOperatorKind.Sort && top.ConstantCount is > 0)
        {
            var grandChild = childPlan.Children[0];
            var useBatch = ctx.BatchModeEnabled && childGroup.EstimatedRows >= CostConstants.BatchModeRowstoreThreshold;
            var topNSortCost = OperatorCostModel.CostSort(
                grandChild.Cost,
                childGroup.EstimatedRows,
                group.AverageRowBytes,
                ctx,
                new SortOptions(IsTopNSort: true, TopN: top.ConstantCount, BatchMode: useBatch));

            var topNSort = childPlan with
            {
                Cost = topNSortCost,
                Metadata = childPlan.Details with { IsTopNSort = true, TopN = top.ConstantCount, CompiledMemoryGrantKb = topNSortCost.MemoryGrantKb },
                IsBatchMode = useBatch,
            };

            var topCost = OperatorCostModel.CostTop(topNSort.Cost, group.EstimatedRows, top.Offset ?? 0L, ctx);
            return
            [
                new PhysicalPlanNode(
                    PhysicalOperatorKind.Top,
                    "Top",
                    group.EstimatedRows,
                    group.AverageRowBytes,
                    topCost,
                    [topNSort],
                    new PhysicalPlanMetadata(TopN: top.ConstantCount) { Offset = top.Offset })
                {
                    DeliveredOrder = topNSort.DeliveredOrder,
                    IsParallel = required.Parallel,
                },
            ];
        }

        var regularTopCost = OperatorCostModel.CostTop(childPlan.Cost, group.EstimatedRows, top.Offset ?? 0L, ctx);
        return
        [
            new PhysicalPlanNode(
                PhysicalOperatorKind.Top,
                "Top",
                group.EstimatedRows,
                group.AverageRowBytes,
                regularTopCost,
                [childPlan],
                new PhysicalPlanMetadata(TopN: top.ConstantCount) { Offset = top.Offset })
            {
                DeliveredOrder = childPlan.DeliveredOrder,
                IsParallel = required.Parallel,
            },
        ];
    }

    private static PhysicalPlanNode EnforceRequiredOrder(
        PhysicalPlanNode plan,
        IReadOnlyList<SortKey> requiredOrder,
        CostModelContext ctx)
    {
        if (PhysicalProperties.OrderSatisfies(plan.DeliveredOrder, requiredOrder))
        {
            return plan;
        }

        var useBatch = ctx.BatchModeEnabled && plan.EstimatedRows >= CostConstants.BatchModeRowstoreThreshold;
        var sortCost = OperatorCostModel.CostSort(plan.Cost, plan.EstimatedRows, plan.AverageRowBytes, ctx, new SortOptions(BatchMode: useBatch));
        return new PhysicalPlanNode(
            PhysicalOperatorKind.Sort,
            "Sort",
            plan.EstimatedRows,
            plan.AverageRowBytes,
            sortCost,
            [plan],
            new PhysicalPlanMetadata { CompiledMemoryGrantKb = sortCost.MemoryGrantKb })
        {
            DeliveredOrder = requiredOrder,
            IsParallel = plan.IsParallel,
            IsBatchMode = useBatch,
        };
    }

    private static PhysicalPlanNode? WrapWithGatherIfParallel(PhysicalPlanNode? plan, int dop)
    {
        if (plan is null || !plan.IsParallel || dop <= 1)
        {
            return plan;
        }

        var exchangeCost = OperatorCostModel.CostExchange(
            plan.Cost,
            plan.EstimatedRows,
            plan.AverageRowBytes,
            4,
            dop,
            new ExchangeOptions(IsOrderPreserving: plan.DeliveredOrder.Count > 0));
        return new PhysicalPlanNode(
            PhysicalOperatorKind.ParallelExchange,
            "Parallelism(GatherStreams)",
            plan.EstimatedRows,
            plan.AverageRowBytes,
            exchangeCost,
            [plan])
        {
            DeliveredOrder = plan.DeliveredOrder,
            IsParallel = false,
        };
    }

    private static PhysicalPlanNode? PickCheaper(PhysicalPlanNode? current, PhysicalPlanNode? candidate)
    {
        if (candidate is null)
        {
            return current;
        }

        if (current is null)
        {
            return candidate;
        }

        return candidate.Cost.SubtreeCost < current.Cost.SubtreeCost ? candidate : current;
    }

    private static List<SortKey> BuildIndexOrder(CatalogIndex index)
    {
        var keys = new List<SortKey>(index.KeyColumns.Count);
        for (var i = 0; i < index.KeyColumns.Count; i++)
        {
            var desc = i < index.KeyColumnIsDescending.Count && index.KeyColumnIsDescending[i];
            keys.Add(new SortKey(index.KeyColumns[i], desc));
        }

        return keys;
    }

    private static bool IndexCovers(CatalogTable table, CatalogIndex index, IReadOnlyList<string> requiredColumns)
    {
        if (requiredColumns.Count == 0)
        {
            return true;
        }

        var covered = new HashSet<string>(index.KeyColumns, StringComparer.OrdinalIgnoreCase);
        covered.UnionWith(index.IncludedColumns);
        var clustered = table.Indexes.FirstOrDefault(i => i.IsClustered && !i.IsDisabled);
        if (clustered is not null)
        {
            covered.UnionWith(clustered.KeyColumns);
        }

        return requiredColumns.All(c => covered.Contains(c));
    }

    private static bool IsSargableOnLeadingKey(IFilterPredicate predicate, CatalogIndex index)
    {
        if (index.KeyColumns.Count == 0)
        {
            return false;
        }

        var leadingCol = index.KeyColumns[0];
        return ContainsSargableColumnPredicate(predicate, leadingCol);
    }

    private static bool ContainsSargableColumnPredicate(IFilterPredicate predicate, string columnName) =>
        predicate switch
        {
            ColumnComparisonPredicate cmp when cmp.Operator != ComparisonOperator.NotEqual
                => string.Equals(cmp.ColumnName, columnName, StringComparison.OrdinalIgnoreCase),
            ColumnBetweenPredicate btw
                => string.Equals(btw.ColumnName, columnName, StringComparison.OrdinalIgnoreCase),
            ColumnInListPredicate { IsNot: false } inList
                => string.Equals(inList.ColumnName, columnName, StringComparison.OrdinalIgnoreCase),
            AndFilterPredicate andPred
                => andPred.Children.Any(c => ContainsSargableColumnPredicate(c, columnName)),
            _ => false,
        };
}
