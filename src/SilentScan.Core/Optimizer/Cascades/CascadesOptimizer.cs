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
        return OptimizeLogical(logicalTree, ceOptions, costContext, hints ?? statement.OptimizerHints);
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
        var preferParallel = StatementHints.UsesHint(effectiveHints, "ENABLE_PARALLEL_PLAN_PREFERENCE")
            || StatementHints.QueryTraceOnFlags(effectiveHints).Contains(8649);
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
        var commuteInSearch1 = !forceOrder;
        if (commuteInSearch1)
        {
            ExploreMemo(memo, ceOptions, allowBushy: false);
        }

        var preserveRootOrder = RootRequiresOrder(rootOp);
        (bestPlan, var bestSerialCost, completedStage) = RunSearch1(memo, rootGroupId, bestPlan, commuteInSearch1, joinHints, ceOptions, costContext, disableRowGoal, rootRowGoal, preferParallel, preserveRootOrder);
        if (bestPlan is not null && bestPlan.Cost.SubtreeCost <= Search1StopThreshold)
        {
            return new OptimizationResult(bestPlan, completedStage, false);
        }

        (bestPlan, completedStage) = RunSearch2(memo, rootGroupId, bestPlan, bestSerialCost, !forceOrder, joinHints, costContext, ceOptions, disableRowGoal, rootRowGoal, preferParallel, preserveRootOrder);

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
        if (rootGroup.TableCount < 2
            && !joinHints.HasAny
            && rootOp is LogGet or LogSelect or LogSort or LogTop or LogGroupBy { GroupByColumns.Count: 0, HasAggregateExpressions: true }
            && !HasMultipleIndexChoices(rootOp))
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

    private static bool HasMultipleIndexChoices(ILogicalOp op)
    {
        return op switch
        {
            LogSelect { Child: LogGet get } sel => get.Table.Indexes.Count(i => IsEligibleSeekIndex(i, sel.Predicate, get.Table)) >= 2
                || (get.Table.Indexes.Any(i => !i.IsClustered && !i.IsDisabled)
                    && get.Table.Indexes.Any(i => i.IsClustered && !i.IsDisabled)),
            LogSort sort => HasMultipleIndexChoices(sort.Child),
            LogTop top => HasMultipleIndexChoices(top.Child),
            LogGroupBy gb => HasMultipleIndexChoices(gb.Child),
            _ => false,
        };
    }

    private static bool RootRequiresOrder(ILogicalOp op) => op switch
    {
        LogSort => true,
        LogTop top => RootRequiresOrder(top.Child),
        _ => false,
    };

    private static (PhysicalPlanNode? Plan, double BestSerialCost, OptimizationStage Stage) RunSearch1(
        CascadesMemo memo,
        int rootGroupId,
        PhysicalPlanNode? bestSoFar,
        bool allowCommute,
        JoinHintFlags joinHints,
        CardinalityModelOptions ceOptions,
        CostModelContext costContext,
        bool disableRowGoal,
        double rootRowGoal,
        bool preferParallel,
        bool preserveRootOrder)
    {
        ClearWinners(memo);
        var s1Serial = new SearchSettings(true, allowCommute, false, joinHints, ceOptions, disableRowGoal);
        var bestPlan = PickCheaper(bestSoFar, OptimizeGroup(memo, rootGroupId, new PhysicalProperties([], Parallel: false, rootRowGoal), s1Serial, costContext));
        var bestSerialCost = bestPlan?.Cost.SubtreeCost ?? double.MaxValue;
        var completedStage = OptimizationStage.Search1Serial;

        if (bestPlan is not null
            && costContext.EffectiveDop > 1
            && (preferParallel || bestSerialCost > costContext.CostThresholdForParallelism))
        {
            ClearWinners(memo);
            var s1Parallel = new SearchSettings(true, allowCommute, true, joinHints, ceOptions, disableRowGoal);
            var parallelChild = OptimizeGroup(memo, rootGroupId, new PhysicalProperties([], Parallel: true, rootRowGoal), s1Parallel, costContext);
            var gathered = WrapWithGatherIfParallel(parallelChild, costContext.EffectiveDop, preserveRootOrder);
            if (gathered is not null && (preferParallel || gathered.Cost.SubtreeCost < bestPlan.Cost.SubtreeCost))
            {
                bestPlan = gathered;
                completedStage = OptimizationStage.Search1Parallel;
            }
        }

        return (bestPlan, bestSerialCost, completedStage);
    }

    private static (PhysicalPlanNode? Plan, OptimizationStage Stage) RunSearch2(
        CascadesMemo memo,
        int rootGroupId,
        PhysicalPlanNode? bestSoFar,
        double bestSerialCostSoFar,
        bool allowCommute,
        JoinHintFlags joinHints,
        CostModelContext costContext,
        CardinalityModelOptions ceOptions,
        bool disableRowGoal,
        double rootRowGoal,
        bool preferParallel,
        bool preserveRootOrder)
    {
        if (allowCommute)
        {
            ExploreMemo(memo, ceOptions, allowBushy: true);
        }

        ClearWinners(memo);
        var s2Serial = new SearchSettings(true, allowCommute, false, joinHints, ceOptions, disableRowGoal);
        var s2SerialPlan = OptimizeGroup(memo, rootGroupId, new PhysicalProperties([], false, rootRowGoal), s2Serial, costContext);
        var bestSerialCost = Math.Min(bestSerialCostSoFar, s2SerialPlan?.Cost.SubtreeCost ?? double.MaxValue);
        var s2Best = PickCheaper(bestSoFar, s2SerialPlan);

        var allowParallel = costContext.EffectiveDop > 1 && (preferParallel || bestSerialCost > costContext.CostThresholdForParallelism);
        if (allowParallel)
        {
            ClearWinners(memo);
            var s2Parallel = new SearchSettings(true, allowCommute, true, joinHints, ceOptions, disableRowGoal);
            var s2ParPlan = OptimizeGroup(memo, rootGroupId, new PhysicalProperties([], true, rootRowGoal), s2Parallel, costContext);
            s2ParPlan = WrapWithGatherIfParallel(s2ParPlan, costContext.EffectiveDop, preserveRootOrder);
            s2Best = preferParallel && s2ParPlan is not null ? s2ParPlan : PickCheaper(s2Best, s2ParPlan);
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

    private static void ExploreMemo(CascadesMemo memo, CardinalityModelOptions ceOptions, bool allowBushy = true)
    {
        var maxPasses = allowBushy ? 4 : 2;
        for (var pass = 0; pass < maxPasses; pass++)
        {
            var groupCount = memo.Groups.Count;
            var addedAny = false;
            for (var g = 0; g < groupCount; g++)
            {
                var group = memo.Groups[g];
                var initialCount = group.LogicalExpressions.Count;
                for (var i = 0; i < initialCount; i++)
                {
                    var expr = group.LogicalExpressions[i];
                    if (expr.Kind != MemoExprKind.Join || expr.LogicalOp is not LogJoin join || join.IsApply || join.IsNullAware)
                    {
                        continue;
                    }

                    var swappedKind = SwapJoinKind(join.Kind);
                    var swappedPreds = join.Predicates.Select(SwapJoinPredicate).ToList();
                    var swappedJoin = new LogJoin(join.Right, join.Left, swappedKind, swappedPreds, join.ResidualPredicates);
                    var prevExprCount = group.LogicalExpressions.Count;
                    memo.AddJoinToExistingOrNewGroup(expr.ChildGroupIds[1], expr.ChildGroupIds[0], swappedJoin, group.GroupId);
                    if (group.LogicalExpressions.Count > prevExprCount)
                    {
                        addedAny = true;
                    }

                    if (join.Kind == JoinKind.Inner && (allowBushy || group.TableCount <= 4))
                    {
                        var beforeGroups = memo.Groups.Count;
                        var beforeExprs = group.LogicalExpressions.Count;
                        TryApplyJoinAssociativity(memo, group, expr, join, ceOptions);
                        if (allowBushy)
                        {
                            TryApplyLeftJoinAssociativity(memo, group, expr, join, ceOptions);
                        }

                        TryApplyOuterOrSemiJoinSwitch(memo, group, expr, join, ceOptions);

                        if (memo.Groups.Count > beforeGroups || group.LogicalExpressions.Count > beforeExprs)
                        {
                            addedAny = true;
                        }
                    }

                    if (join.Kind == JoinKind.LeftSemi && !join.IsApply && !join.IsNullAware && join.Predicates.Count > 0)
                    {
                        if (TryApplyLeftSemiToInnerDistinct(memo, group, expr, join, ceOptions))
                        {
                            addedAny = true;
                        }
                    }
                }

                for (var i = 0; i < initialCount; i++)
                {
                    var expr = group.LogicalExpressions[i];
                    if (expr.Kind == MemoExprKind.GroupBy && expr.LogicalOp is LogGroupBy gb)
                    {
                        if (TryPushGroupByDown(memo, group, expr, gb, ceOptions))
                        {
                            addedAny = true;
                        }
                    }
                }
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
            var hasUnresolved = false;
            foreach (var p in parentJoin.Predicates)
            {
                var inB = GroupMatchesPredicateSide(bGroup, p.LeftTableAlias, p.LeftColumnName);
                var inA = GroupMatchesPredicateSide(aGroup, p.LeftTableAlias, p.LeftColumnName);
                var inC = GroupMatchesPredicateSide(rightGroup, p.RightTableAlias, p.RightColumnName);
                if (inB && !inA && inC)
                {
                    bcPreds.Add(p);
                }
                else if (inA && !inB && inC)
                {
                    acPreds.Add(p);
                }
                else if (inB && inC)
                {
                    bcPreds.Add(p);
                }
                else if (inA)
                {
                    acPreds.Add(p);
                }
                else
                {
                    hasUnresolved = true;
                    break;
                }
            }

            if (hasUnresolved || bcPreds.Count == 0)
            {
                continue;
            }

            var mergedResiduals = MergeResidualPredicates(leftJoin.ResidualPredicates, parentJoin.ResidualPredicates);
            var bcJoin = new LogJoin(leftJoin.Right, parentJoin.Right, JoinKind.Inner, bcPreds);
            var bcGroupId = memo.CreateOrGetJoinGroup(bGroupId, rightGroupId, bcJoin, ceOptions);
            var outerPreds = acPreds.Count == 0 ? leftJoin.Predicates : [.. leftJoin.Predicates, .. acPreds];
            var reordered = new LogJoin(leftJoin.Left, bcJoin, JoinKind.Inner, outerPreds, mergedResiduals);
            memo.AddJoinToExistingOrNewGroup(aGroupId, bcGroupId, reordered, parentGroup.GroupId);
        }
    }

    private static void TryApplyLeftJoinAssociativity(
        CascadesMemo memo,
        MemoGroup parentGroup,
        MemoGroupExpr parentExpr,
        LogJoin parentJoin,
        CardinalityModelOptions ceOptions)
    {
        var leftGroupId = parentExpr.ChildGroupIds[0];
        var leftGroup = memo.GetGroup(leftGroupId);
        var rightGroup = memo.GetGroup(parentExpr.ChildGroupIds[1]);

        foreach (var rightExpr in rightGroup.LogicalExpressions.ToList())
        {
            if (rightExpr.Kind != MemoExprKind.Join || rightExpr.LogicalOp is not LogJoin { Kind: JoinKind.Inner } rightJoin)
            {
                continue;
            }

            var bGroupId = rightExpr.ChildGroupIds[0];
            var cGroupId = rightExpr.ChildGroupIds[1];
            var bGroup = memo.GetGroup(bGroupId);
            var cGroup = memo.GetGroup(cGroupId);

            var abPreds = new List<JoinPredicate>();
            var acPreds = new List<JoinPredicate>();
            var hasUnresolved = false;
            foreach (var p in parentJoin.Predicates)
            {
                var inB = GroupMatchesPredicateSide(bGroup, p.RightTableAlias, p.RightColumnName);
                var inC = GroupMatchesPredicateSide(cGroup, p.RightTableAlias, p.RightColumnName);
                var inA = GroupMatchesPredicateSide(leftGroup, p.LeftTableAlias, p.LeftColumnName);
                if (inB && !inC && inA)
                {
                    abPreds.Add(p);
                }
                else if (inC && !inB && inA)
                {
                    acPreds.Add(p);
                }
                else if (inB && inA)
                {
                    abPreds.Add(p);
                }
                else if (inC)
                {
                    acPreds.Add(p);
                }
                else
                {
                    hasUnresolved = true;
                    break;
                }
            }

            if (hasUnresolved || abPreds.Count == 0)
            {
                continue;
            }

            var mergedResiduals = MergeResidualPredicates(rightJoin.ResidualPredicates, parentJoin.ResidualPredicates);
            var abJoin = new LogJoin(parentJoin.Left, rightJoin.Left, JoinKind.Inner, abPreds);
            var abGroupId = memo.CreateOrGetJoinGroup(leftGroupId, bGroupId, abJoin, ceOptions);
            var outerPreds = acPreds.Count == 0 ? rightJoin.Predicates : [.. rightJoin.Predicates, .. acPreds];
            var reordered = new LogJoin(abJoin, rightJoin.Right, JoinKind.Inner, outerPreds, mergedResiduals);
            memo.AddJoinToExistingOrNewGroup(abGroupId, cGroupId, reordered, parentGroup.GroupId);
        }
    }

    private static void TryApplyOuterOrSemiJoinSwitch(
        CascadesMemo memo,
        MemoGroup parentGroup,
        MemoGroupExpr parentExpr,
        LogJoin parentJoin,
        CardinalityModelOptions ceOptions)
    {
        var leftGroupId = parentExpr.ChildGroupIds[0];
        var leftGroup = memo.GetGroup(leftGroupId);
        var cGroupId = parentExpr.ChildGroupIds[1];
        var cGroup = memo.GetGroup(cGroupId);

        foreach (var leftExpr in leftGroup.LogicalExpressions.ToList())
        {
            if (leftExpr.Kind != MemoExprKind.Join
                || leftExpr.LogicalOp is not LogJoin leftJoin
                || leftJoin.IsApply
                || leftJoin.IsNullAware
                || leftJoin.Kind is not (JoinKind.LeftOuter or JoinKind.LeftSemi))
            {
                continue;
            }

            var aGroupId = leftExpr.ChildGroupIds[0];
            var bGroupId = leftExpr.ChildGroupIds[1];
            var aGroup = memo.GetGroup(aGroupId);
            var bGroup = memo.GetGroup(bGroupId);

            var allReferenceOnlyAC = parentJoin.Predicates.All(p =>
                !GroupMatchesPredicateSide(bGroup, p.LeftTableAlias, p.LeftColumnName)
                && !GroupMatchesPredicateSide(bGroup, p.RightTableAlias, p.RightColumnName)
                && (GroupMatchesPredicateSide(aGroup, p.LeftTableAlias, p.LeftColumnName)
                    || GroupMatchesPredicateSide(cGroup, p.RightTableAlias, p.RightColumnName)));
            if (!allReferenceOnlyAC)
            {
                continue;
            }

            var acJoin = new LogJoin(leftJoin.Left, parentJoin.Right, JoinKind.Inner, parentJoin.Predicates, parentJoin.ResidualPredicates);
            var acGroupId = memo.CreateOrGetJoinGroup(aGroupId, cGroupId, acJoin, ceOptions);
            var switched = new LogJoin(acJoin, leftJoin.Right, leftJoin.Kind, leftJoin.Predicates, leftJoin.ResidualPredicates);
            memo.AddJoinToExistingOrNewGroup(acGroupId, bGroupId, switched, parentGroup.GroupId);
        }
    }

    private static bool TryApplyLeftSemiToInnerDistinct(
        CascadesMemo memo,
        MemoGroup parentGroup,
        MemoGroupExpr expr,
        LogJoin join,
        CardinalityModelOptions ceOptions)
    {
        var eqPreds = join.Predicates.Where(p => p.Operator == ComparisonOperator.Equal).ToList();
        if (eqPreds.Count == 0 || eqPreds.Count != join.Predicates.Count)
        {
            return false;
        }

        var leftGroupId = expr.ChildGroupIds[0];
        var rightGroupId = expr.ChildGroupIds[1];
        var distinctCols = eqPreds.Select(p => p.RightColumnName).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        var distinctRight = new LogGroupBy(join.Right, distinctCols, HasAggregateExpressions: false);
        var distinctGroupId = memo.CreateOrGetGroupByGroup(rightGroupId, distinctRight, ceOptions);
        var innerJoin = new LogJoin(join.Left, distinctRight, JoinKind.Inner, join.Predicates, join.ResidualPredicates);
        var prevCount = parentGroup.LogicalExpressions.Count;
        memo.AddJoinToExistingOrNewGroup(leftGroupId, distinctGroupId, innerJoin, parentGroup.GroupId);
        return parentGroup.LogicalExpressions.Count > prevCount;
    }

    private static bool TryPushGroupByDown(
        CascadesMemo memo,
        MemoGroup group,
        MemoGroupExpr expr,
        LogGroupBy gb,
        CardinalityModelOptions ceOptions)
    {
        if (gb.HasGroupingSets || gb.HasAggregateExpressions || gb.GroupByColumns.Count == 0 || expr.ChildGroupIds.Count != 1)
        {
            return false;
        }

        var childGroup = memo.GetGroup(expr.ChildGroupIds[0]);
        var gbSet = gb.GroupByColumns.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var added = false;

        foreach (var childExpr in childGroup.LogicalExpressions.ToList())
        {
            if (childExpr.Kind == MemoExprKind.UnionAll && childExpr.LogicalOp is LogUnionAll unionAll && childExpr.ChildGroupIds.Count == 2)
            {
                var pushedLeft = new LogGroupBy(unionAll.Left, gb.GroupByColumns, HasAggregateExpressions: false);
                var pushedRight = new LogGroupBy(unionAll.Right, gb.GroupByColumns, HasAggregateExpressions: false);
                var leftGbId = memo.CreateOrGetGroupByGroup(childExpr.ChildGroupIds[0], pushedLeft, ceOptions);
                var rightGbId = memo.CreateOrGetGroupByGroup(childExpr.ChildGroupIds[1], pushedRight, ceOptions);
                var pushedUnion = unionAll with { Left = pushedLeft, Right = pushedRight };
                var unionGroupId = memo.CreateOrGetUnionAllGroup(leftGbId, rightGbId, pushedUnion);
                var key = $"GroupBy({unionGroupId}:{string.Join(",", gb.GroupByColumns)}:False:False)";
                if (group.TryAddExpression(new MemoGroupExpr(MemoExprKind.GroupBy, [unionGroupId], key, gb with { Child = pushedUnion })))
                {
                    added = true;
                }
            }
            else if (childExpr.Kind == MemoExprKind.Join && childExpr.LogicalOp is LogJoin { Kind: JoinKind.Inner, IsApply: false, IsNullAware: false } innerJoin && childExpr.ChildGroupIds.Count == 2)
            {
                var leftJoinGroup = memo.GetGroup(childExpr.ChildGroupIds[0]);
                var rightJoinGroup = memo.GetGroup(childExpr.ChildGroupIds[1]);
                var allColsInLeft = gb.GroupByColumns.All(c => GroupHasColumn(leftJoinGroup, c))
                    && innerJoin.Predicates.All(p => gbSet.Contains(p.LeftColumnName));
                var allColsInRight = gb.GroupByColumns.All(c => GroupHasColumn(rightJoinGroup, c))
                    && innerJoin.Predicates.All(p => gbSet.Contains(p.RightColumnName));

                if (allColsInLeft)
                {
                    var pushedLeft = new LogGroupBy(innerJoin.Left, gb.GroupByColumns, HasAggregateExpressions: false);
                    var leftGbId = memo.CreateOrGetGroupByGroup(childExpr.ChildGroupIds[0], pushedLeft, ceOptions);
                    var pushedJoin = innerJoin with { Left = pushedLeft };
                    var joinGroupId = memo.CreateOrGetJoinGroup(leftGbId, childExpr.ChildGroupIds[1], pushedJoin, ceOptions);
                    var key = $"GroupBy({joinGroupId}:{string.Join(",", gb.GroupByColumns)}:False:False)";
                    if (group.TryAddExpression(new MemoGroupExpr(MemoExprKind.GroupBy, [joinGroupId], key, gb with { Child = pushedJoin })))
                    {
                        added = true;
                    }
                }
                else if (allColsInRight)
                {
                    var pushedRight = new LogGroupBy(innerJoin.Right, gb.GroupByColumns, HasAggregateExpressions: false);
                    var rightGbId = memo.CreateOrGetGroupByGroup(childExpr.ChildGroupIds[1], pushedRight, ceOptions);
                    var pushedJoin = innerJoin with { Right = pushedRight };
                    var joinGroupId = memo.CreateOrGetJoinGroup(childExpr.ChildGroupIds[0], rightGbId, pushedJoin, ceOptions);
                    var key = $"GroupBy({joinGroupId}:{string.Join(",", gb.GroupByColumns)}:False:False)";
                    if (group.TryAddExpression(new MemoGroupExpr(MemoExprKind.GroupBy, [joinGroupId], key, gb with { Child = pushedJoin })))
                    {
                        added = true;
                    }
                }
            }
        }

        return added;
    }

    private static IReadOnlyList<IFilterPredicate>? MergeResidualPredicates(
        IReadOnlyList<IFilterPredicate>? first,
        IReadOnlyList<IFilterPredicate>? second)
    {
        if (first is not { Count: > 0 })
        {
            return second is { Count: > 0 } ? second : null;
        }

        if (second is not { Count: > 0 })
        {
            return first;
        }

        return [.. first, .. second];
    }

    private static bool GroupMatchesPredicateSide(MemoGroup group, string? tableAlias, string columnName) =>
        tableAlias is not null
            ? group.TableAliases.Contains(tableAlias)
            : GroupHasColumn(group, columnName);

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
        return new JoinPredicate(rightCol, leftCol, flippedOp, predicate.RightTableAlias, predicate.LeftTableAlias);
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
                if (required.RequiredOrder.Count > 0 && required.RowGoal > 0.0)
                {
                    var allowBackward = !candidate.IsParallel && CanScanBackward(candidate);
                    if (PhysicalProperties.OrderSatisfies(candidate.DeliveredOrder, required.RequiredOrder, candidate.EqualityBoundColumns, allowBackward, candidate.EquivalentColumns))
                    {
                        best = PickCheaper(best, candidate);
                    }
                }
                else
                {
                    var satisfied = EnforceRequiredOrder(candidate, required.RequiredOrder, ctx);
                    best = PickCheaper(best, satisfied);
                }
            }
        }

        if (required.RequiredOrder.Count > 0 && required.RowGoal > 0.0)
        {
            var fullUnordered = OptimizeGroup(memo, groupId, new PhysicalProperties([], required.Parallel, 0.0), settings, baseCtx);
            if (fullUnordered is not null)
            {
                var sortedFull = EnforceRequiredOrder(fullUnordered, required.RequiredOrder, ctx);
                best = PickCheaper(best, sortedFull);
            }
        }

        if (required.Parallel && ctx.EffectiveDop > 1 && group.TableCount == 1)
        {
            var serialPlan = OptimizeGroup(memo, groupId, required with { Parallel = false }, settings, baseCtx);
            if (serialPlan is not null && !serialPlan.IsBatchMode)
            {
                var distributed = WrapWithBroadcastExchange(serialPlan, serialPlan.EstimatedRows, ctx.EffectiveDop);
                var distributedSatisfied = EnforceRequiredOrder(distributed, required.RequiredOrder, ctx);
                best = PickCheaper(best, distributedSatisfied);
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
            MemoExprKind.Sort => ImplementSort(memo, expr, required, settings, ctx),
            MemoExprKind.SequenceProject => ImplementSequenceProject(memo, expr, required, settings, ctx),
            MemoExprKind.Top => ImplementTop(memo, group, expr, required, settings, ctx),
            MemoExprKind.UnionAll => ImplementUnionAll(memo, group, expr, required, settings, ctx),
            _ => [],
        };
    }

    private static List<PhysicalPlanNode> ImplementSequenceProject(
        CascadesMemo memo,
        MemoGroupExpr expr,
        PhysicalProperties required,
        SearchSettings settings,
        CostModelContext ctx)
    {
        var seqProj = (LogSequenceProject)expr.LogicalOp;
        var childGroup = memo.GetGroup(expr.ChildGroupIds[0]);
        var isBatchDriver = ctx.BatchModeEnabled && seqProj.IsWindowAggregate && childGroup.EstimatedRows >= CostConstants.BatchModeRowstoreThreshold;
        var results = new List<PhysicalPlanNode>();

        var childReq = seqProj.OrderBy.Count > 0
            ? new PhysicalProperties(seqProj.OrderBy, required.Parallel, RowGoal: 0.0)
            : new PhysicalProperties(required.RequiredOrder, required.Parallel, RowGoal: 0.0);
        var childPlan = OptimizeGroup(memo, expr.ChildGroupIds[0], childReq, settings, ctx);
        if (childPlan is not null)
        {
            results.Add(isBatchDriver ? childPlan with { IsBatchMode = true } : childPlan);
        }

        if (isBatchDriver && seqProj.OrderBy.Count > 0)
        {
            var unorderedChild = OptimizeGroup(memo, expr.ChildGroupIds[0], new PhysicalProperties([], required.Parallel, RowGoal: 0.0), settings, ctx);
            if (unorderedChild is not null
                && !PhysicalProperties.OrderSatisfies(unorderedChild.DeliveredOrder, seqProj.OrderBy, unorderedChild.EqualityBoundColumns, allowBackwardScan: false, unorderedChild.EquivalentColumns))
            {
                var sortCost = OperatorCostModel.CostSort(
                    unorderedChild.Cost,
                    unorderedChild.EstimatedRows,
                    unorderedChild.AverageRowBytes,
                    ctx,
                    new SortOptions(BatchMode: true));
                results.Add(new PhysicalPlanNode(
                    PhysicalOperatorKind.Sort,
                    $"Sort({string.Join(",", seqProj.OrderBy.Select(k => k.Descending ? $"{k.ColumnName} DESC" : k.ColumnName))})",
                    unorderedChild.EstimatedRows,
                    unorderedChild.AverageRowBytes,
                    sortCost,
                    [unorderedChild],
                    new PhysicalPlanMetadata(KeyColumnCount: seqProj.OrderBy.Count)
                    {
                        CompiledMemoryGrantKb = sortCost.OwnMemoryGrantKb,
                    })
                {
                    DeliveredOrder = seqProj.OrderBy,
                    IsParallel = required.Parallel,
                    IsBatchMode = true,
                });
            }
        }

        return results;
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

        var hints = get.TableHints;
        var allowScan = hints is not { ForceSeek: true };
        var allowSeek = hints is not { ForceScan: true };

        var clustered = table.Indexes.FirstOrDefault(i => i.IsClustered && !i.IsDisabled && !i.IsColumnstore);
        if (allowScan && clustered is not null && MatchesIndexHint(clustered, hints, isHeap: false))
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
                ActiveRowGoal = partialScan ? rowsToRead : 0.0,
            });
        }
        else if (allowScan && clustered is null && MatchesIndexHint(null, hints, isHeap: true))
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
                ActiveRowGoal = partialScan ? rowsToRead : 0.0,
            });
        }

        if (allowScan)
        {
            foreach (var nci in table.Indexes.Where(i => !i.IsClustered && !i.IsFiltered && IsBTreeIndex(i) && MatchesIndexHint(i, hints, isHeap: false)))
        {
            var nciPages = Math.Max(1.0, nci.PageCount ?? Math.Ceiling(totalPages * 0.4));
            var nciOrder = BuildIndexOrder(nci);
            if (IndexCovers(table, nci, get.RequiredColumns))
            {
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
                    DeliveredOrder = nciOrder,
                    IsParallel = required.Parallel,
                    ActiveRowGoal = partialScan ? rowsToRead : 0.0,
                });
            }
            else if (required.RequiredOrder.Count > 0
                && PhysicalProperties.OrderSatisfies(nciOrder, required.RequiredOrder, equalityBoundColumns: null, allowBackwardScan: true))
            {
                var scanCost = OperatorCostModel.CostRangeScanOrSeek(rowsToRead, totalRows, nciPages, isSeek: partialScan, ctx);
                var scanNode = new PhysicalPlanNode(
                    PhysicalOperatorKind.IndexScan,
                    $"IndexScan({table.QualifiedName}.{nci.Name})",
                    totalRows,
                    avgBytes,
                    scanCost,
                    [],
                    new PhysicalPlanMetadata(table, nci))
                {
                    DeliveredOrder = nciOrder,
                    IsParallel = required.Parallel,
                    ActiveRowGoal = partialScan ? rowsToRead : 0.0,
                };
                var lookupCost = OperatorCostModel.CostKeyOrRidLookup(rowsToRead, totalPages, isOrdered: false, ctx);
                var lookupNode = new PhysicalPlanNode(
                    PhysicalOperatorKind.KeyLookup,
                    $"KeyLookup({table.QualifiedName})",
                    totalRows,
                    avgBytes,
                    lookupCost,
                    [],
                    new PhysicalPlanMetadata(table, nci))
                {
                    IsParallel = required.Parallel,
                };
                var nlLocal = OperatorCostModel.CostNestedLoopsJoin(
                    new JoinChildInput(scanCost, rowsToRead, avgBytes),
                    OperatorCost.Zero,
                    ctx);
                var combined = new OperatorCost(
                    scanCost.IoCost + lookupCost.IoCost,
                    scanCost.CpuCost + lookupCost.CpuCost + nlLocal.LocalCost,
                    scanCost.SubtreeCost + lookupCost.SubtreeCost + nlLocal.LocalCost,
                    scanCost.MemoryGrantKb,
                    scanCost.SpillIoCost,
                    0.0,
                    scanCost.EffectiveSubtreeIoCost + lookupCost.EffectiveSubtreeIoCost);
                results.Add(new PhysicalPlanNode(
                    PhysicalOperatorKind.NestedLoopsJoin,
                    $"NestedLoopsJoin(IndexScan({table.QualifiedName}.{nci.Name}), KeyLookup({table.QualifiedName}))",
                    totalRows,
                    avgBytes,
                    combined,
                    [scanNode, lookupNode],
                    new PhysicalPlanMetadata(table, nci))
                {
                    DeliveredOrder = nciOrder,
                    IsParallel = required.Parallel,
                    ActiveRowGoal = partialScan ? rowsToRead : 0.0,
                });
            }
        }
        }

        return results;
    }

    private static bool MatchesIndexHint(CatalogIndex? index, LogGetTableHints? hints, bool isHeap)
    {
        if (hints?.ForcedIndexes is not { Count: > 0 } forced)
        {
            return true;
        }

        if (isHeap)
        {
            return forced.Any(f => string.Equals(f, "0", StringComparison.OrdinalIgnoreCase));
        }

        if (index is null)
        {
            return false;
        }

        return forced.Any(f =>
            string.Equals(f, index.Name, StringComparison.OrdinalIgnoreCase)
            || (index.IsClustered && string.Equals(f, "1", StringComparison.OrdinalIgnoreCase)));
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
            if (get.TableHints is not { ForceScan: true })
            {
                AddSeekCandidates(table, get, sel.Predicate, group, settings, ctx, results, required.RowGoal);
                AddOrIndexUnionCandidates(table, get, sel.Predicate, group, settings, ctx, results, required.RowGoal);
            }
        }

        var childRowGoal = PhysicalProperties.CalculateChildRowGoal(childGroup.EstimatedRows, group.EstimatedRows, required.RowGoal);
        var childPlan = OptimizeGroup(memo, expr.ChildGroupIds[0], new PhysicalProperties(required.RequiredOrder, required.Parallel, childRowGoal), settings, ctx);
        if (childPlan is not null)
        {
            var activeGoal = required.RowGoal > 0.0 && required.RowGoal < group.EstimatedRows ? required.RowGoal : 0.0;
            if (childPlan.Kind is PhysicalOperatorKind.TableScan or PhysicalOperatorKind.ClusteredIndexScan or PhysicalOperatorKind.IndexScan)
            {
                results.Add(childPlan with
                {
                    EstimatedRows = group.EstimatedRows,
                    Metadata = childPlan.Details with { Predicate = sel.Predicate },
                    ActiveRowGoal = activeGoal > 0.0 ? activeGoal : childPlan.ActiveRowGoal,
                });
            }
            else
            {
                var filterInputRows = childRowGoal > 0.0 ? childRowGoal : childGroup.EstimatedRows;
                var filterCost = OperatorCostModel.CostFilter(childPlan.Cost, filterInputRows, ctx);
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
                    EqualityBoundColumns = childPlan.EqualityBoundColumns,
                    IsParallel = required.Parallel,
                    ActiveRowGoal = activeGoal,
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
        List<PhysicalPlanNode> results,
        double rowGoal = 0.0)
    {
        var totalRows = Math.Max(1.0, group.BaseRows);
        var filteredRows = Math.Max(1.0, group.EstimatedRows);
        var totalPages = Math.Max(1.0, table.DataPageCount ?? Math.Ceiling(totalRows / 20.0));

        foreach (var index in table.Indexes.Where(i => IsEligibleSeekIndex(i, predicate, table) && MatchesIndexHint(i, get.TableHints, isHeap: false)))
        {
            AddIndexCandidate(
                new SeekLookupArgs(table, index, predicate, group, totalRows, filteredRows, ResolveIndexPages(index, totalPages), totalPages, settings.Parallel, rowGoal),
                get,
                settings.CeOptions,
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
        && !index.IsVectorIndex
        && (!index.IsFiltered || MatchesFilteredIndex(predicate, index, table));

    private static double ResolveIndexPages(CatalogIndex index, double totalPages)
    {
        var fallback = index.IsFiltered ? Math.Ceiling(totalPages * 0.1) : totalPages;
        return Math.Max(1.0, index.PageCount ?? fallback);
    }

    private static void AddIndexCandidate(
        SeekLookupArgs args,
        LogGet get,
        CardinalityModelOptions ceOptions,
        CostModelContext ctx,
        List<PhysicalPlanNode> results)
    {
        var index = args.Index;
        var table = args.Table;
        var prefix = ExtractIndexSeekPrefix(args.Predicate, index);
        if (prefix.SeekConjuncts.Count == 0)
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

        var seekPred = CombineConjuncts(prefix.SeekConjuncts)!;
        var rawSeekRows = Math.Min(args.TotalRows, Math.Max(1.0, FilterCardinalityEstimator.EstimateRows(table, seekPred, ceOptions)));
        var rowGoalFraction = args.RowGoal > 0.0 && args.RowGoal < args.FilteredRows
            ? Math.Clamp(args.RowGoal / args.FilteredRows, 0.0, 1.0)
            : 1.0;
        var seekRows = Math.Max(1.0, rawSeekRows * rowGoalFraction);
        var indexCoveredResiduals = new List<IFilterPredicate>();
        var tableResiduals = new List<IFilterPredicate>();
        foreach (var res in prefix.ResidualConjuncts)
        {
            if (IsPredicateCoveredByIndex(table, index, res))
            {
                indexCoveredResiduals.Add(res);
            }
            else
            {
                tableResiduals.Add(res);
            }
        }

        var fullResidual = CombineConjuncts(prefix.ResidualConjuncts);
        if (index.IsClustered || IndexCovers(table, index, get.RequiredColumns))
        {
            var kind = index.IsClustered ? PhysicalOperatorKind.ClusteredIndexSeek : PhysicalOperatorKind.IndexSeek;
            var opPrefix = index.IsClustered ? "ClusteredIndexSeek" : "IndexSeek";
            var seekCost = OperatorCostModel.CostRangeScanOrSeek(seekRows, args.TotalRows, args.IndexPages, isSeek: true, ctx);

            results.Add(new PhysicalPlanNode(
                kind,
                $"{opPrefix}({table.QualifiedName}.{index.Name})",
                args.FilteredRows,
                args.Group.AverageRowBytes,
                seekCost,
                [],
                new PhysicalPlanMetadata(table, index)
                {
                    IsSeek = true,
                    Predicate = args.Predicate,
                    SeekPredicate = seekPred,
                    ResidualPredicate = fullResidual,
                    ResidualCoveredByIndex = true,
                })
            {
                DeliveredOrder = BuildIndexOrder(index),
                EqualityBoundColumns = prefix.EqualityBoundColumns,
                IsParallel = args.Parallel,
                ActiveRowGoal = args.RowGoal > 0.0 && args.RowGoal < args.FilteredRows ? args.RowGoal : 0.0,
            });
            return;
        }

        results.Add(BuildIndexSeekWithKeyLookupCore(
            args,
            prefix,
            seekPred,
            seekRows,
            indexCoveredResiduals,
            tableResiduals,
            fullResidual,
            ceOptions,
            ctx));
    }

    private static void AddOrIndexUnionCandidates(
        CatalogTable table,
        LogGet get,
        IFilterPredicate predicate,
        MemoGroup group,
        SearchSettings settings,
        CostModelContext ctx,
        List<PhysicalPlanNode> results,
        double rowGoal = 0.0)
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

        var clusteredKeys = table.Indexes.FirstOrDefault(i => i.IsClustered && !i.IsDisabled && !i.IsColumnstore)?.KeyColumns ?? [];
        var armPlans = new List<PhysicalPlanNode>(armCount);
        var needsPostLookup = false;
        var allArmsOrderedByClusteredKey = clusteredKeys.Count > 0;
        foreach (var arm in arms)
        {
            var armCols = new HashSet<string>(clusteredKeys, StringComparer.OrdinalIgnoreCase);
            CollectPredicateColumns(arm, armCols);
            var keyOnlyGet = get with { RequiredColumns = [.. armCols] };
            var armRows = Math.Max(1.0, FilterCardinalityEstimator.EstimateRows(table, arm, settings.CeOptions));
            var armCandidates = new List<PhysicalPlanNode>();
            var armGroup = new MemoGroup(0, 1, group.BaseRows, armRows, group.AverageRowBytes, table, group.TableAliases);
            AddSeekCandidates(table, keyOnlyGet, arm, armGroup, settings, ctx, armCandidates, rowGoal);
            var bestArm = armCandidates.OrderBy(p => p.Cost.SubtreeCost).FirstOrDefault();
            if (bestArm is null)
            {
                return;
            }

            var nonOrRequiredCols = get.RequiredColumns.Where(c => !otherArmCols.Contains(c)).ToList();
            if (nonOrRequiredCols.Count > 0
                && (bestArm.Details.Index is not { } armIdx || (!armIdx.IsClustered && !IndexCovers(table, armIdx, nonOrRequiredCols))))
            {
                needsPostLookup = true;
            }

            if (allArmsOrderedByClusteredKey)
            {
                var keyOrder = clusteredKeys.Select(k => new SortKey(k)).ToList();
                if (!PhysicalProperties.OrderSatisfies(bestArm.DeliveredOrder, keyOrder, bestArm.EqualityBoundColumns, allowBackwardScan: false))
                {
                    allArmsOrderedByClusteredKey = false;
                }
            }

            armPlans.Add(bestArm);
        }

        var filteredRows = Math.Max(1.0, group.EstimatedRows);
        var dop = Math.Max(1, ctx.EffectiveDop);
        var concatCpu = (filteredRows * CostConstants.TopCpuPerRow) / dop;
        var totalArmRows = Math.Max(filteredRows, armPlans.Sum(a => a.EstimatedRows));
        var concatIo = armPlans.Sum(a => a.Cost.EffectiveSubtreeIoCost);
        var concatTotalCpu = armPlans.Sum(a => a.Cost.CpuCost) + concatCpu;
        var concatSubtree = armPlans.Sum(a => a.Cost.SubtreeCost) + concatCpu;
        var concatGrant = armPlans.Max(a => a.Cost.MemoryGrantKb);
        var concatSpill = armPlans.Sum(a => a.Cost.SpillIoCost);

        var concatNode = new PhysicalPlanNode(
            PhysicalOperatorKind.Concatenation,
            "Concatenation",
            totalArmRows,
            group.AverageRowBytes,
            new OperatorCost(concatIo, concatTotalCpu, concatSubtree, concatGrant, concatSpill, 0.0, concatIo),
            armPlans,
            new PhysicalPlanMetadata(table) { Predicate = predicate })
        {
            IsParallel = settings.Parallel,
        };

        PhysicalPlanNode unionPlan;
        if (otherArmCols.Count >= 2)
        {
            if (allArmsOrderedByClusteredKey)
            {
                var mergeStartupCost = concatNode.Cost with
                {
                    CpuCost = concatNode.Cost.CpuCost + CostConstants.MergeStartupCpu,
                    SubtreeCost = concatNode.Cost.SubtreeCost + CostConstants.MergeStartupCpu,
                };
                var dedupCost = OperatorCostModel.CostStreamAggregate(mergeStartupCost, totalArmRows, filteredRows, false, ctx);
                unionPlan = new PhysicalPlanNode(
                    PhysicalOperatorKind.StreamAggregate,
                    "StreamAggregate",
                    filteredRows,
                    group.AverageRowBytes,
                    dedupCost,
                    [concatNode],
                    new PhysicalPlanMetadata(table) { Predicate = predicate, GroupByColumns = [.. otherArmCols] })
                {
                    IsParallel = settings.Parallel,
                };
            }
            else
            {
                var dedupCost = OperatorCostModel.CostSort(concatNode.Cost, totalArmRows, group.AverageRowBytes, ctx);
                unionPlan = new PhysicalPlanNode(
                    PhysicalOperatorKind.Sort,
                    "Sort",
                    filteredRows,
                    group.AverageRowBytes,
                    dedupCost,
                    [concatNode],
                    new PhysicalPlanMetadata(table) { Predicate = predicate, CompiledMemoryGrantKb = dedupCost.OwnMemoryGrantKb })
                {
                    IsParallel = settings.Parallel,
                };
            }
        }
        else
        {
            unionPlan = concatNode with { EstimatedRows = filteredRows };
        }

        if (needsPostLookup)
        {
            var tablePages = Math.Max(1.0, table.DataPageCount ?? Math.Ceiling(group.BaseRows / 20.0));
            var lookupCost = OperatorCostModel.CostKeyOrRidLookup(filteredRows, tablePages, isOrdered: false, ctx);
            var lookupNode = new PhysicalPlanNode(
                PhysicalOperatorKind.KeyLookup,
                $"KeyLookup({table.QualifiedName})",
                filteredRows,
                group.AverageRowBytes,
                lookupCost,
                [],
                new PhysicalPlanMetadata(table) { Predicate = predicate })
            {
                IsParallel = settings.Parallel,
            };
            var nlLocal = OperatorCostModel.CostNestedLoopsJoin(
                new JoinChildInput(unionPlan.Cost, filteredRows, group.AverageRowBytes),
                OperatorCost.Zero,
                ctx);
            var combinedCost = new OperatorCost(
                unionPlan.Cost.IoCost + lookupCost.IoCost,
                unionPlan.Cost.CpuCost + lookupCost.CpuCost + nlLocal.LocalCost,
                unionPlan.Cost.SubtreeCost + lookupCost.SubtreeCost + nlLocal.LocalCost,
                unionPlan.Cost.MemoryGrantKb + lookupCost.MemoryGrantKb,
                unionPlan.Cost.SpillIoCost + lookupCost.SpillIoCost,
                0.0,
                unionPlan.Cost.EffectiveSubtreeIoCost + lookupCost.EffectiveSubtreeIoCost);
            unionPlan = new PhysicalPlanNode(
                PhysicalOperatorKind.NestedLoopsJoin,
                $"NestedLoopsJoin(KeyLookup({table.QualifiedName}))",
                filteredRows,
                group.AverageRowBytes,
                combinedCost,
                [unionPlan, lookupNode],
                new PhysicalPlanMetadata(table) { Predicate = predicate })
            {
                IsParallel = settings.Parallel,
            };
        }

        results.Add(unionPlan);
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
        => FilterPredicateSubsumption.FlattenAndConjuncts(predicate);

    private static bool MatchesFilteredIndex(IFilterPredicate queryPredicate, CatalogIndex index, CatalogTable table)
        => FilterPredicateSubsumption.MatchesFilterDefinition(queryPredicate, index.FilterDefinition, table);

    private readonly record struct SeekLookupArgs(
        CatalogTable Table,
        CatalogIndex Index,
        IFilterPredicate Predicate,
        MemoGroup Group,
        double TotalRows,
        double FilteredRows,
        double IndexPages,
        double TablePages,
        bool Parallel,
        double RowGoal = 0.0);

    private static PhysicalPlanNode BuildIndexSeekWithKeyLookupCore(
        SeekLookupArgs args,
        SeekPrefixResult prefix,
        IFilterPredicate seekPred,
        double seekRows,
        List<IFilterPredicate> indexCoveredResiduals,
        List<IFilterPredicate> tableResiduals,
        IFilterPredicate? fullResidual,
        CardinalityModelOptions ceOptions,
        CostModelContext ctx)
    {
        var seekCost = OperatorCostModel.CostRangeScanOrSeek(seekRows, args.TotalRows, args.IndexPages, isSeek: true, ctx);

        var rowGoalFraction = args.RowGoal > 0.0 && args.RowGoal < args.FilteredRows
            ? Math.Clamp(args.RowGoal / args.FilteredRows, 0.0, 1.0)
            : 1.0;
        var lookupInputRows = indexCoveredResiduals.Count > 0
            ? Math.Max(1.0, Math.Min(seekRows, FilterCardinalityEstimator.EstimateRows(
                args.Table,
                CombineConjuncts([.. prefix.SeekConjuncts, .. indexCoveredResiduals])!,
                ceOptions) * rowGoalFraction))
            : seekRows;

        var indexCoveredPred = CombineConjuncts([.. prefix.SeekConjuncts, .. indexCoveredResiduals]) ?? seekPred;
        var seekNode = new PhysicalPlanNode(
            PhysicalOperatorKind.IndexSeek,
            $"IndexSeek({args.Table.QualifiedName}.{args.Index.Name})",
            lookupInputRows,
            args.Group.AverageRowBytes,
            seekCost,
            [],
            new PhysicalPlanMetadata(args.Table, args.Index)
            {
                IsSeek = true,
                Predicate = indexCoveredPred,
                SeekPredicate = seekPred,
                ResidualPredicate = CombineConjuncts(indexCoveredResiduals),
                ResidualCoveredByIndex = true,
            })
        {
            DeliveredOrder = BuildIndexOrder(args.Index),
            EqualityBoundColumns = prefix.EqualityBoundColumns,
            IsParallel = args.Parallel,
            ActiveRowGoal = args.RowGoal > 0.0 && args.RowGoal < args.FilteredRows ? args.RowGoal : 0.0,
        };

        var isOrderedLookup = args.Index.KeyColumns.Count > 0
            && args.Index.KeyColumns.All(prefix.EqualityBoundColumns.Contains);
        var lookupCost = OperatorCostModel.CostKeyOrRidLookup(lookupInputRows, args.TablePages, isOrdered: isOrderedLookup, ctx);

        var lookupNode = new PhysicalPlanNode(
            PhysicalOperatorKind.KeyLookup,
            $"KeyLookup({args.Table.QualifiedName})",
            args.FilteredRows,
            args.Group.AverageRowBytes,
            lookupCost,
            [],
            new PhysicalPlanMetadata(args.Table)
            {
                Predicate = args.Predicate,
                SeekPredicate = seekPred,
                ResidualPredicate = CombineConjuncts(tableResiduals),
                ResidualCoveredByIndex = false,
                IsOrderedLookup = isOrderedLookup,
            })
        {
            IsParallel = args.Parallel,
        };

        var nlCost = OperatorCostModel.CostNestedLoopsJoin(
            new JoinChildInput(seekCost, lookupInputRows, args.Group.AverageRowBytes),
            new OperatorCost(CostConstants.RandomReadIo, CostConstants.RangeCpuStartup + CostConstants.RangeCpuPerRow, CostConstants.RandomReadIo + CostConstants.RangeCpuStartup + CostConstants.RangeCpuPerRow),
            ctx,
            new NestedLoopsOptions(InnerRebindIoFactor: 1.0, IsCorrelated: true, DistinctOuterKeys: lookupInputRows));

        var totalNlCost = new OperatorCost(
            seekCost.IoCost + lookupCost.IoCost,
            nlCost.LocalCost + seekCost.CpuCost + lookupCost.CpuCost,
            seekCost.SubtreeCost + lookupCost.SubtreeCost + nlCost.LocalCost,
            seekCost.MemoryGrantKb + lookupCost.MemoryGrantKb,
            seekCost.SpillIoCost + lookupCost.SpillIoCost,
            0.0,
            seekCost.EffectiveSubtreeIoCost + lookupCost.EffectiveSubtreeIoCost);

        return new PhysicalPlanNode(
            PhysicalOperatorKind.NestedLoopsJoin,
            $"NestedLoopsJoin(IndexSeek({args.Table.QualifiedName}.{args.Index.Name}), KeyLookup({args.Table.QualifiedName}))",
            args.FilteredRows,
            args.Group.AverageRowBytes,
            totalNlCost,
            [seekNode, lookupNode],
            new PhysicalPlanMetadata(args.Table, JoinKind: JoinKind.Inner)
            {
                Predicate = args.Predicate,
                SeekPredicate = seekPred,
                ResidualPredicate = fullResidual,
                ResidualCoveredByIndex = tableResiduals.Count == 0,
            })
        {
            DeliveredOrder = seekNode.DeliveredOrder,
            EqualityBoundColumns = prefix.EqualityBoundColumns,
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
            var canPushOrderToOuter = required.RequiredOrder.Count > 0
                && required.RequiredOrder.All(k => GroupHasColumn(leftGroup, k.ColumnName));
            var outerOrder = canPushOrderToOuter ? required.RequiredOrder : [];
            var nlLeftPlan = (outerGoal > 0.0 || outerOrder.Count > 0)
                ? OptimizeGroup(memo, leftGroupId, new PhysicalProperties(outerOrder, required.Parallel, outerGoal), settings, ctx) ?? leftPlan
                : leftPlan;
            if (nlLeftPlan.Kind == PhysicalOperatorKind.Sort && outerGoal > 0.0)
            {
                nlLeftPlan = OptimizeGroup(memo, leftGroupId, new PhysicalProperties(outerOrder, required.Parallel, 0.0), settings, ctx) ?? nlLeftPlan;
            }

            PhysicalPlanNode nlRightPlan = rightPlan;
            if (join.Kind is JoinKind.LeftSemi or JoinKind.LeftAntiSemi && !settings.DisableRowGoal)
            {
                double semiRightGoal;
                if (join.Predicates.Count == 0)
                {
                    semiRightGoal = 1.0;
                }
                else
                {
                    var rightDistinct = eqPreds.Count > 0
                        ? EstimateDistinctOnGroup(rightGroup, eqPreds[0].RightColumnName)
                        : Math.Max(1.0, Math.Sqrt(rightGroup.EstimatedRows));
                    var expectedMatchesPerOuter = Math.Max(1.0, rightGroup.EstimatedRows / Math.Max(1.0, rightDistinct));
                    semiRightGoal = Math.Min(rightGroup.EstimatedRows, Math.Max(1.0, rightGroup.EstimatedRows / expectedMatchesPerOuter));
                }

                if (semiRightGoal < rightGroup.EstimatedRows)
                {
                    nlRightPlan = OptimizeGroup(memo, rightGroupId, new PhysicalProperties([], required.Parallel, semiRightGoal), settings, ctx) ?? rightPlan;
                }
            }
            var nlArgs = args with { LeftPlan = nlLeftPlan, RightPlan = nlRightPlan };
            AddNestedLoopsCandidates(memo, nlArgs, outerGoal, ctx, results);
        }

        if (!join.IsApply && !join.IsNullAware && eqPreds.Count > 0 && (allowAll || settings.JoinHints.ForceHash))
        {
            var canPropagateProbeGoal = join.Kind != JoinKind.LeftAntiSemi;
            var probeGoal = canPropagateProbeGoal
                ? PhysicalProperties.CalculateChildRowGoal(rightGroup.EstimatedRows, group.EstimatedRows, required.RowGoal)
                : 0.0;
            var hashRightPlan = probeGoal > 0.0
                ? OptimizeGroup(memo, rightGroupId, new PhysicalProperties([], required.Parallel, probeGoal), settings, ctx) ?? rightPlan
                : rightPlan;
            results.Add(BuildHashJoinCandidate(args with { RightPlan = hashRightPlan }, probeGoal, ctx));
        }

        if (!join.IsApply && !join.IsNullAware && eqPreds.Count > 0 && settings.AllowMergeJoin && (allowAll || settings.JoinHints.ForceMerge))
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
        CascadesMemo memo,
        JoinImplementArgs args,
        double outerRowGoal,
        CostModelContext ctx,
        List<PhysicalPlanNode> results)
    {
        var effectiveOuterRows = outerRowGoal > 0.0 ? outerRowGoal : args.LeftGroup.EstimatedRows;
        var innerPages = Math.Max(
            1.0,
            args.RightGroup.SingleTable?.DataPageCount
            ?? Math.Ceiling((args.RightGroup.EstimatedRows * Math.Max(8, args.RightGroup.AverageRowBytes)) / CostConstants.PageSizeBytes));
        var rewindIoFactor = innerPages > ctx.EstimatedPagesCached
            ? Math.Clamp((innerPages - ctx.EstimatedPagesCached) / innerPages, 0.0, 1.0)
            : 0.0;
        var effectiveInnerRowsPerExec = args.Join.Kind is JoinKind.LeftSemi or JoinKind.LeftAntiSemi
            ? 1.0
            : (args.RightPlan.ActiveRowGoal > 0.0
                ? Math.Min(args.RightPlan.ActiveRowGoal, args.RightGroup.EstimatedRows)
                : args.RightGroup.EstimatedRows);
        var residualCostUnits = (args.Join.ResidualPredicates?.Count ?? 0) * 3.0;
        var nlCost = OperatorCostModel.CostNestedLoopsJoin(
            new JoinChildInput(args.LeftPlan.Cost, effectiveOuterRows, args.LeftGroup.AverageRowBytes),
            args.RightPlan.Cost,
            ctx,
            new NestedLoopsOptions(
                InnerRebindIoFactor: 0.0,
                InnerRewindIoFactor: rewindIoFactor,
                IsCorrelated: false,
                DistinctOuterKeys: 1.0,
                ResidualPredicateCost: residualCostUnits,
                InnerRowsPerExecution: effectiveInnerRowsPerExec));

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
            EqualityBoundColumns = args.LeftPlan.EqualityBoundColumns,
            IsParallel = args.Required.Parallel,
            ActiveRowGoal = args.Required.RowGoal > 0.0 && args.Required.RowGoal < args.Group.EstimatedRows ? args.Required.RowGoal : 0.0,
        });

        if (effectiveOuterRows > 1.0
            && args.RightGroup.EstimatedRows > 0.0
            && args.RightPlan.Cost.EffectiveSubtreeIoCost > 0.0)
        {
            var numCols = Math.Max(1, args.RightGroup.AverageRowBytes / 8);
            var spoolCost = OperatorCostModel.CostTableSpool(
                args.RightPlan.Cost,
                args.RightGroup.EstimatedRows,
                args.RightGroup.AverageRowBytes,
                numCols,
                ctx);
            var spoolNode = new PhysicalPlanNode(
                PhysicalOperatorKind.TableSpool,
                "TableSpool",
                args.RightGroup.EstimatedRows,
                args.RightGroup.AverageRowBytes,
                spoolCost,
                [args.RightPlan])
            {
                DeliveredOrder = args.RightPlan.DeliveredOrder,
                EqualityBoundColumns = args.RightPlan.EqualityBoundColumns,
                IsParallel = args.Required.Parallel,
            };
            var dop = Math.Max(1, ctx.EffectiveDop);
            var readPerRow = CostConstants.SpoolReadCpuPerRowLegacy;
            var perRewindCpu = (args.RightGroup.EstimatedRows * (readPerRow + numCols * CostConstants.ComputeScalarCpuPerRow)) / dop;
            var nlLocalCpu = (effectiveOuterRows * Math.Max(1.0, effectiveInnerRowsPerExec) * CostConstants.NestedLoopsCpuPerOuterRow) / dop;
            var totalRewindCpu = Math.Max(0.0, effectiveOuterRows - 1.0) * perRewindCpu;
            var spooledNlCost = new OperatorCost(
                spoolCost.IoCost,
                nlLocalCpu + spoolCost.CpuCost + totalRewindCpu,
                args.LeftPlan.Cost.SubtreeCost + nlLocalCpu + spoolCost.SubtreeCost + totalRewindCpu,
                args.LeftPlan.Cost.MemoryGrantKb + spoolCost.MemoryGrantKb,
                args.LeftPlan.Cost.SpillIoCost + spoolCost.SpillIoCost,
                0.0,
                args.LeftPlan.Cost.EffectiveSubtreeIoCost + spoolCost.EffectiveSubtreeIoCost);
            results.Add(new PhysicalPlanNode(
                PhysicalOperatorKind.NestedLoopsJoin,
                "NestedLoopsJoin",
                args.Group.EstimatedRows,
                args.Group.AverageRowBytes,
                spooledNlCost,
                [args.LeftPlan, spoolNode],
                new PhysicalPlanMetadata(JoinKind: args.Join.Kind) { JoinPredicates = args.Join.Predicates })
            {
                DeliveredOrder = args.LeftPlan.DeliveredOrder,
                EqualityBoundColumns = args.LeftPlan.EqualityBoundColumns,
                IsParallel = args.Required.Parallel,
            });
        }

        var sargablePreds = args.Join.Predicates
            .Where(p => p.Operator is ComparisonOperator.Equal or ComparisonOperator.LessThan or ComparisonOperator.LessThanOrEqual or ComparisonOperator.GreaterThan or ComparisonOperator.GreaterThanOrEqual)
            .ToList();
        if (sargablePreds.Count > 0
            && args.RightGroup.SingleTable is { } rightTable
            && args.RightGroup.LogicalExpressions.Any(e => e.Kind is MemoExprKind.Get or MemoExprKind.Select or MemoExprKind.Top or MemoExprKind.Sort)
            && args.Join.Kind is JoinKind.Inner or JoinKind.LeftOuter or JoinKind.LeftSemi or JoinKind.LeftAntiSemi)
        {
            AddCorrelatedIndexSeekJoinCandidates(
                memo,
                new CorrelatedJoinArgs(args.LeftPlan, args.LeftGroup, rightTable, args.RightGroup, args.Group, args.Join, sargablePreds, args.Required.Parallel, effectiveOuterRows, args.Settings.CeOptions, args.Settings.DisableRowGoal),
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
        var useBatch = IsPromisingBatchModeBinaryJoin(args, effectiveProbeRows, ctx);

        var leftChild = args.LeftPlan;
        var rightChild = args.RightPlan;
        var bitmapProbeRows = (useBatch || (args.Required.Parallel && ctx.EffectiveDop > 1))
            && args.Join.Kind is JoinKind.Inner or JoinKind.LeftSemi or JoinKind.RightSemi
            && args.LeftGroup.EstimatedRows > 0.0
            && args.LeftGroup.EstimatedRows < effectiveProbeRows * 0.5
            ? Math.Max(args.LeftGroup.EstimatedRows, effectiveProbeRows * Math.Clamp(args.LeftGroup.EstimatedRows / Math.Max(1.0, effectiveProbeRows) * 1.5, 0.2, 1.0))
            : effectiveProbeRows;
        if (args.Required.Parallel && ctx.EffectiveDop > 1 && !useBatch)
        {
            var repartLeft = WrapWithRepartitionExchange(args.LeftPlan, args.LeftGroup.EstimatedRows, args.EqPreds.Count, ctx.EffectiveDop, isOrderPreserving: false);
            var repartRight = WrapWithRepartitionExchange(args.RightPlan, bitmapProbeRows, args.EqPreds.Count, ctx.EffectiveDop, isOrderPreserving: false);
            var repartPlan = BuildHashJoinNode(args, repartLeft, repartRight, args.LeftGroup.EstimatedRows, bitmapProbeRows, effectiveOutRows, useBatch, ctx);

            if (args.LeftGroup.EstimatedRows < bitmapProbeRows && args.Join.Kind is JoinKind.Inner or JoinKind.RightOuter or JoinKind.RightSemi or JoinKind.RightAntiSemi)
            {
                var broadcastRows = args.LeftGroup.EstimatedRows * ctx.EffectiveDop;
                var broadcastLeft = WrapWithBroadcastExchange(args.LeftPlan, broadcastRows, ctx.EffectiveDop);
                var broadcastPlan = BuildHashJoinNode(args, broadcastLeft, rightChild, args.LeftGroup.EstimatedRows, bitmapProbeRows, effectiveOutRows, useBatch, ctx);
                return broadcastPlan.Cost.SubtreeCost < repartPlan.Cost.SubtreeCost ? broadcastPlan : repartPlan;
            }

            return repartPlan;
        }

        return BuildHashJoinNode(args, leftChild, rightChild, args.LeftGroup.EstimatedRows, bitmapProbeRows, effectiveOutRows, useBatch, ctx);
    }

    private static PhysicalPlanNode BuildHashJoinNode(
        JoinImplementArgs args,
        PhysicalPlanNode leftChild,
        PhysicalPlanNode rightChild,
        double buildRows,
        double probeRows,
        double effectiveOutRows,
        bool useBatch,
        CostModelContext ctx)
    {
        var hashCost = OperatorCostModel.CostHashJoin(
            new JoinChildInput(leftChild.Cost, buildRows, args.LeftGroup.AverageRowBytes),
            new JoinChildInput(rightChild.Cost, probeRows, args.RightGroup.AverageRowBytes),
            effectiveOutRows,
            ctx,
            new HashJoinOptions(HashKeyColumns: args.EqPreds.Count, IsFullOuter: args.Join.Kind == JoinKind.FullOuter, BatchMode: useBatch));

        return new PhysicalPlanNode(
            PhysicalOperatorKind.HashJoin,
            "HashJoin",
            args.Group.EstimatedRows,
            args.Group.AverageRowBytes,
            hashCost,
            [leftChild, rightChild],
            new PhysicalPlanMetadata(JoinKind: args.Join.Kind, KeyColumnCount: args.EqPreds.Count)
            {
                CompiledMemoryGrantKb = hashCost.OwnMemoryGrantKb,
                JoinPredicates = args.Join.Predicates,
            })
        {
            IsParallel = args.Required.Parallel,
            IsBatchMode = useBatch,
            ActiveRowGoal = args.Required.RowGoal > 0.0 && args.Required.RowGoal < args.Group.EstimatedRows ? args.Required.RowGoal : 0.0,
        };
    }

    private static PhysicalPlanNode WrapWithRepartitionExchange(
        PhysicalPlanNode child,
        double rows,
        int hashKeyColumns,
        int dop,
        bool isOrderPreserving)
    {
        var hashKeyBytes = hashKeyColumns * 8;
        var exchCost = OperatorCostModel.CostExchange(
            child.Cost,
            rows,
            child.AverageRowBytes,
            4,
            dop,
            new ExchangeOptions(IsOrderPreserving: isOrderPreserving, HashKeyBytes: hashKeyBytes, HashKeyColumns: hashKeyColumns));
        return new PhysicalPlanNode(
            PhysicalOperatorKind.ParallelExchange,
            "Parallelism(RepartitionStreams)",
            rows,
            child.AverageRowBytes,
            exchCost,
            [child],
            new PhysicalPlanMetadata
            {
                ExchangeOutputColumns = 4,
                ExchangeHashKeyColumns = hashKeyColumns,
                ExchangeHashKeyBytes = hashKeyBytes,
            })
        {
            DeliveredOrder = isOrderPreserving ? child.DeliveredOrder : [],
            EqualityBoundColumns = isOrderPreserving ? child.EqualityBoundColumns : null,
            IsParallel = true,
        };
    }

    private static PhysicalPlanNode WrapWithBroadcastExchange(
        PhysicalPlanNode child,
        double broadcastRows,
        int dop)
    {
        var exchCost = OperatorCostModel.CostExchange(
            child.Cost,
            broadcastRows,
            child.AverageRowBytes,
            4,
            dop,
            new ExchangeOptions(IsOrderPreserving: false));
        return new PhysicalPlanNode(
            PhysicalOperatorKind.ParallelExchange,
            "Parallelism(DistributeStreams)",
            broadcastRows,
            child.AverageRowBytes,
            exchCost,
            [child],
            new PhysicalPlanMetadata { ExchangeOutputColumns = 4 })
        {
            IsParallel = true,
        };
    }

    private static void AddMergeJoinCandidate(
        CascadesMemo memo,
        JoinImplementArgs args,
        CostModelContext ctx,
        List<PhysicalPlanNode> results)
    {
        var mergeDesc = args.Required.RequiredOrder.Count > 0 && args.Required.RequiredOrder[0].Descending;
        var leftKeys = args.EqPreds.Select(p => new SortKey(p.LeftColumnName, mergeDesc)).ToList();
        var rightKeys = args.EqPreds.Select(p => new SortKey(p.RightColumnName, mergeDesc)).ToList();
        var leftGoal = PhysicalProperties.CalculateChildRowGoal(args.LeftGroup.EstimatedRows, args.Group.EstimatedRows, args.Required.RowGoal);
        var rightGoal = PhysicalProperties.CalculateChildRowGoal(args.RightGroup.EstimatedRows, args.Group.EstimatedRows, args.Required.RowGoal);
        var sortedLeft = OptimizeGroup(memo, args.LeftGroupId, new PhysicalProperties(leftKeys, args.Required.Parallel, leftGoal), args.Settings, ctx);
        var sortedRight = OptimizeGroup(memo, args.RightGroupId, new PhysicalProperties(rightKeys, args.Required.Parallel, rightGoal), args.Settings, ctx);
        if (sortedLeft is null || sortedRight is null)
        {
            return;
        }

        var leftCols = args.EqPreds.Select(p => p.LeftColumnName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var isSemiOrAnti = args.Join.Kind is JoinKind.LeftSemi or JoinKind.LeftAntiSemi or JoinKind.RightSemi or JoinKind.RightAntiSemi;
        var isManyToMany = !isSemiOrAnti && !IsJoinKeyUnique(args.LeftGroup, leftCols);
        var leftDistinct = EstimateMultiColumnDistinctOnGroup(args.LeftGroup, [.. args.EqPreds.Select(p => p.LeftColumnName)], args.Settings.CeOptions);
        var rightDistinct = EstimateMultiColumnDistinctOnGroup(args.RightGroup, [.. args.EqPreds.Select(p => p.RightColumnName)], args.Settings.CeOptions);
        var effectiveLeftRows = leftGoal > 0.0 && leftGoal < args.LeftGroup.EstimatedRows ? leftGoal : args.LeftGroup.EstimatedRows;
        var effectiveRightRows = rightGoal > 0.0 && rightGoal < args.RightGroup.EstimatedRows ? rightGoal : args.RightGroup.EstimatedRows;
        var effectiveOutRows = args.Required.RowGoal > 0.0 && args.Required.RowGoal < args.Group.EstimatedRows ? args.Required.RowGoal : args.Group.EstimatedRows;

        var leftRowsPerGroup = Math.Max(1.0, effectiveLeftRows / Math.Max(1.0, leftDistinct));
        var rightRowsPerGroup = Math.Max(1.0, effectiveRightRows / Math.Max(1.0, rightDistinct));
        var matchedGroups = Math.Max(1.0, Math.Min(Math.Min(leftDistinct, rightDistinct), Math.Ceiling(effectiveOutRows / Math.Max(1.0, leftRowsPerGroup * rightRowsPerGroup))));

        var mergeLeft = args.Required.Parallel && ctx.EffectiveDop > 1
            ? WrapWithRepartitionExchange(sortedLeft, effectiveLeftRows, args.EqPreds.Count, ctx.EffectiveDop, isOrderPreserving: true)
            : sortedLeft;
        var mergeRight = args.Required.Parallel && ctx.EffectiveDop > 1
            ? WrapWithRepartitionExchange(sortedRight, effectiveRightRows, args.EqPreds.Count, ctx.EffectiveDop, isOrderPreserving: true)
            : sortedRight;

        var mergeCost = OperatorCostModel.CostMergeJoin(
            new JoinChildInput(mergeLeft.Cost, effectiveLeftRows, args.LeftGroup.AverageRowBytes),
            new JoinChildInput(mergeRight.Cost, effectiveRightRows, args.RightGroup.AverageRowBytes),
            effectiveOutRows,
            ctx,
            new MergeJoinOptions(
                IsManyToMany: isManyToMany,
                DistinctGroups: matchedGroups,
                IsFullOuter: args.Join.Kind == JoinKind.FullOuter,
                RightRowsPerGroup: rightRowsPerGroup));

        IReadOnlyList<SortKey> deliveredOrder = args.Join.Kind switch
        {
            JoinKind.FullOuter => [],
            JoinKind.RightOuter or JoinKind.RightSemi or JoinKind.RightAntiSemi => rightKeys,
            _ => leftKeys,
        };

        var equivCols = args.Join.Kind == JoinKind.Inner ? BuildEquivalentColumns(args.EqPreds) : null;

        results.Add(new PhysicalPlanNode(
            PhysicalOperatorKind.MergeJoin,
            "MergeJoin",
            args.Group.EstimatedRows,
            args.Group.AverageRowBytes,
            mergeCost,
            [mergeLeft, mergeRight],
            new PhysicalPlanMetadata(JoinKind: args.Join.Kind, KeyColumnCount: args.EqPreds.Count)
            {
                IsManyToMany = isManyToMany,
                MergeDistinctGroups = matchedGroups,
                MergeRightRowsPerGroup = rightRowsPerGroup,
                JoinPredicates = args.Join.Predicates,
            })
        {
            DeliveredOrder = deliveredOrder,
            EquivalentColumns = equivCols,
            IsParallel = args.Required.Parallel,
            ActiveRowGoal = args.Required.RowGoal > 0.0 && args.Required.RowGoal < args.Group.EstimatedRows ? args.Required.RowGoal : 0.0,
        });
    }

    private static Dictionary<string, HashSet<string>>? BuildEquivalentColumns(List<JoinPredicate> eqPreds)
    {
        if (eqPreds.Count == 0)
        {
            return null;
        }

        var map = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in eqPreds)
        {
            if (string.Equals(p.LeftColumnName, p.RightColumnName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!map.TryGetValue(p.LeftColumnName, out var leftSet))
            {
                leftSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                map[p.LeftColumnName] = leftSet;
            }

            leftSet.Add(p.RightColumnName);

            if (!map.TryGetValue(p.RightColumnName, out var rightSet))
            {
                rightSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                map[p.RightColumnName] = rightSet;
            }

            rightSet.Add(p.LeftColumnName);
        }

        return map.Count > 0 ? map : null;
    }

    private static bool IsJoinKeyUnique(MemoGroup group, HashSet<string> joinColumns)
    {
        if (group.SingleTable is { } table
            && table.Indexes.Any(i =>
                i.IsUnique
                && !i.IsDisabled
                && !i.IsFiltered
                && i.KeyColumns.Count > 0
                && i.KeyColumns.All(joinColumns.Contains)))
        {
            return true;
        }

        return group.LogicalExpressions.Any(e =>
            e.LogicalOp is LogGroupBy gb
            && gb.GroupByColumns.Count > 0
            && gb.GroupByColumns.All(joinColumns.Contains));
    }

    private static double EstimateMultiColumnDistinctOnGroup(MemoGroup group, IReadOnlyList<string> columns, CardinalityModelOptions ceOptions)
    {
        if (columns.Count <= 1)
        {
            return columns.Count == 1 ? EstimateDistinctOnGroup(group, columns[0]) : Math.Max(1.0, group.EstimatedRows);
        }

        if (group.SingleTable is { } table)
        {
            return GroupByAndTopCardinalityEstimator.EstimateGroupBy(table, columns, Math.Max(1.0, group.BaseRows), Math.Max(1.0, group.EstimatedRows), ceOptions);
        }

        var parts = columns.Select(c => EstimateDistinctOnGroup(group, c)).ToList();
        return GroupByAndTopCardinalityEstimator.CombineDistinctCounts(Math.Max(1.0, group.EstimatedRows), parts, ceOptions);
    }

    private static IFilterPredicate? FindSingleTableSelectPredicate(CascadesMemo memo, MemoGroup group)
    {
        var sel = group.LogicalExpressions.Select(e => e.LogicalOp).OfType<LogSelect>().Select(s => s.Predicate).FirstOrDefault();
        if (sel is not null)
        {
            return sel;
        }

        foreach (var expr in group.LogicalExpressions)
        {
            if (expr.Kind is MemoExprKind.Top or MemoExprKind.Sort && expr.ChildGroupIds.Count > 0)
            {
                var nested = FindSingleTableSelectPredicate(memo, memo.GetGroup(expr.ChildGroupIds[0]));
                if (nested is not null)
                {
                    return nested;
                }
            }
        }

        return null;
    }

    private static long? FindSingleTableTopCount(CascadesMemo memo, MemoGroup group)
    {
        foreach (var expr in group.LogicalExpressions)
        {
            if (expr.LogicalOp is LogTop { ConstantCount: > 0 } top)
            {
                return top.ConstantCount.Value + (top.Offset ?? 0L);
            }

            if (expr.Kind == MemoExprKind.Sort && expr.ChildGroupIds.Count > 0)
            {
                var nested = FindSingleTableTopCount(memo, memo.GetGroup(expr.ChildGroupIds[0]));
                if (nested is not null)
                {
                    return nested;
                }
            }
        }

        return null;
    }

    private static double EstimateDistinctOnGroup(MemoGroup group, string columnName)
    {
        var table = group.SingleTable ?? group.Tables.FirstOrDefault(t => t.FindColumn(columnName) is not null);
        if (table is not null)
        {
            var stat = HistogramEvaluator.FindLeadingColumnStatistics(table, columnName);
            if (stat is not null)
            {
                var baseDistinct = HistogramEvaluator.DistinctCount(stat, Math.Max(1.0, group.BaseRows));
                return Math.Clamp(baseDistinct, 1.0, Math.Max(1.0, group.EstimatedRows));
            }
        }

        return Math.Max(1.0, Math.Sqrt(Math.Max(1.0, group.EstimatedRows)));
    }

    private readonly record struct CorrelatedJoinArgs(
        PhysicalPlanNode LeftPlan,
        MemoGroup LeftGroup,
        CatalogTable RightTable,
        MemoGroup RightGroup,
        MemoGroup ParentGroup,
        LogJoin Join,
        IReadOnlyList<JoinPredicate> EqPreds,
        bool Parallel,
        double EffectiveOuterRows,
        CardinalityModelOptions CeOptions,
        bool DisableRowGoal);

    private static void AddCorrelatedIndexSeekJoinCandidates(
        CascadesMemo memo,
        CorrelatedJoinArgs args,
        CostModelContext ctx,
        List<PhysicalPlanNode> results)
    {
        var rightBaseRows = Math.Max(1.0, args.RightGroup.BaseRows);
        var rightTablePages = Math.Max(1.0, args.RightTable.DataPageCount ?? Math.Ceiling(rightBaseRows / 20.0));
        var innerPredicate = FindSingleTableSelectPredicate(memo, args.RightGroup);
        var innerTopK = FindSingleTableTopCount(memo, args.RightGroup);
        var rightRequiredCols = ExtractRequiredColumns(memo, args.RightGroup);
        var eqJoinCols = args.EqPreds.Select(p => p.RightColumnName).ToHashSet(StringComparer.OrdinalIgnoreCase);

        var combinedConjuncts = new List<IFilterPredicate>(args.EqPreds.Count + 4);
        foreach (var jp in args.EqPreds)
        {
            combinedConjuncts.Add(new ColumnComparisonPredicate(jp.RightColumnName, jp.Operator, null, IsUnknownVariable: true));
        }

        if (innerPredicate is not null)
        {
            combinedConjuncts.AddRange(FlattenAndConjuncts(innerPredicate));
        }

        var combinedPredicate = CombineConjuncts(combinedConjuncts)!;

        foreach (var index in args.RightTable.Indexes.Where(i =>
            IsBTreeIndex(i)
            && i.KeyColumns.Count > 0
            && (!i.IsFiltered || (innerPredicate is not null && MatchesFilteredIndex(innerPredicate, i, args.RightTable)))))
        {
            var prefix = ExtractIndexSeekPrefix(combinedPredicate, index);
            if (prefix.SeekConjuncts.Count == 0 || !prefix.MatchedColumns.Any(eqJoinCols.Contains))
            {
                continue;
            }

            var seekPred = CombineConjuncts(prefix.SeekConjuncts)!;
            var isFullUniqueSeek = index.IsUnique
                && index.KeyColumns.Count > 0
                && index.KeyColumns.All(prefix.EqualityBoundColumns.Contains);
            double rowsPerExec;
            if (isFullUniqueSeek)
            {
                rowsPerExec = 1.0;
            }
            else
            {
                var seekSel = FilterCardinalityEstimator.EstimateSelectivity(args.RightTable, seekPred, args.CeOptions);
                rowsPerExec = Math.Max(1.0, rightBaseRows * seekSel);
            }

            if (innerTopK is > 0)
            {
                rowsPerExec = Math.Min(rowsPerExec, innerTopK.Value);
            }

            if (!args.DisableRowGoal && args.Join.Kind is JoinKind.LeftSemi or JoinKind.LeftAntiSemi)
            {
                rowsPerExec = 1.0;
            }

            var idxPages = Math.Max(1.0, ResolveIndexPages(index, rightTablePages));
            var isCovering = index.IsClustered || IndexCovers(args.RightTable, index, rightRequiredCols);

            var singleSeekCost = OperatorCostModel.CostRangeScanOrSeek(rowsPerExec, rightBaseRows, idxPages, isSeek: true, ctx);

            var seekKind = index.IsClustered ? PhysicalOperatorKind.ClusteredIndexSeek : PhysicalOperatorKind.IndexSeek;
            var seekPrefix = index.IsClustered ? "ClusteredIndexSeek" : "IndexSeek";
            var outerRows = Math.Max(1.0, args.EffectiveOuterRows);
            var outerDistinct = args.EqPreds.Count > 0
                ? EstimateDistinctOnGroup(args.LeftGroup, args.EqPreds[0].LeftColumnName)
                : outerRows;
            var distinctOuter = Math.Max(1.0, Math.Min(outerRows, outerDistinct));

            var innerNode = new PhysicalPlanNode(
                seekKind,
                $"{seekPrefix}({args.RightTable.QualifiedName}.{index.Name})",
                rowsPerExec,
                args.RightGroup.AverageRowBytes,
                singleSeekCost,
                [],
                new PhysicalPlanMetadata(args.RightTable, index)
                {
                    IsSeek = true,
                    SeekPredicate = seekPred,
                    CorrelatedInnerRowsPerExec = rowsPerExec,
                    CorrelatedDistinctOuterKeys = distinctOuter,
                })
            {
                DeliveredOrder = BuildIndexOrder(index),
                EqualityBoundColumns = prefix.EqualityBoundColumns,
                IsParallel = args.Parallel,
            };

            var innerSingleExecCost = singleSeekCost;
            var weightedPages = idxPages;
            if (!isCovering)
            {
                var lookupCost = OperatorCostModel.CostKeyOrRidLookup(rowsPerExec, rightTablePages, isOrdered: false, ctx);

                innerSingleExecCost = new OperatorCost(
                    singleSeekCost.IoCost + lookupCost.IoCost,
                    singleSeekCost.CpuCost + lookupCost.CpuCost,
                    singleSeekCost.SubtreeCost + lookupCost.SubtreeCost,
                    singleSeekCost.MemoryGrantKb + lookupCost.MemoryGrantKb,
                    singleSeekCost.SpillIoCost + lookupCost.SpillIoCost,
                    0.0,
                    singleSeekCost.EffectiveSubtreeIoCost + lookupCost.EffectiveSubtreeIoCost);
                weightedPages = Math.Max(idxPages, rightTablePages);
                innerNode = new PhysicalPlanNode(
                    PhysicalOperatorKind.KeyLookup,
                    $"KeyLookup({args.RightTable.QualifiedName})",
                    rowsPerExec,
                    args.RightGroup.AverageRowBytes,
                    innerSingleExecCost,
                    [innerNode],
                    new PhysicalPlanMetadata(args.RightTable, index)
                    {
                        SeekPredicate = seekPred,
                        CorrelatedInnerRowsPerExec = rowsPerExec,
                        CorrelatedDistinctOuterKeys = distinctOuter,
                    })
                {
                    DeliveredOrder = innerNode.DeliveredOrder,
                    EqualityBoundColumns = prefix.EqualityBoundColumns,
                    IsParallel = args.Parallel,
                };
            }

            var requiredOuterOrder = args.EqPreds.Select(p => new SortKey(p.LeftColumnName)).ToList();
            var isOuterOrdered = requiredOuterOrder.Count > 0
                && PhysicalProperties.OrderSatisfies(args.LeftPlan.DeliveredOrder, requiredOuterOrder, args.LeftPlan.EqualityBoundColumns, allowBackwardScan: true);
            var (rebindFactor, rewindFactor) = OperatorCostModel.ComputeCorrelatedIoFactors(outerRows, distinctOuter, idxPages, isOrdered: isOuterOrdered, cachedPages: ctx.EstimatedPagesCached);
            double? totalInnerIoOverride = null;
            if (!isCovering)
            {
                var safeDistinct = Math.Clamp(distinctOuter, 1.0, outerRows);
                var rebinds = Math.Max(0.0, safeDistinct - 1.0);
                var rewinds = Math.Max(0.0, outerRows - safeDistinct);
                var seekSingleIo = singleSeekCost.EffectiveSubtreeIoCost;
                var seekTotalIo = seekSingleIo
                    + rebinds * seekSingleIo * Math.Clamp(rebindFactor, 0.0, 1.0)
                    + rewinds * seekSingleIo * Math.Clamp(rewindFactor, 0.0, 1.0);
                var totalLookups = Math.Max(1.0, outerRows * rowsPerExec);
                var distinctLookups = Math.Clamp(safeDistinct * rowsPerExec, 1.0, totalLookups);
                var lookupPhysIos = OperatorCostModel.ComputePhysicalIOs(totalLookups, distinctLookups, rightTablePages, ctx.EstimatedPagesCached, isOrdered: false);
                totalInnerIoOverride = seekTotalIo + lookupPhysIos * CostConstants.RandomReadIo;
            }

            var nlCost = OperatorCostModel.CostNestedLoopsJoin(
                new JoinChildInput(args.LeftPlan.Cost, outerRows, args.LeftGroup.AverageRowBytes),
                innerSingleExecCost,
                ctx,
                new NestedLoopsOptions(
                    InnerRebindIoFactor: rebindFactor,
                    InnerRewindIoFactor: rewindFactor,
                    IsCorrelated: true,
                    DistinctOuterKeys: distinctOuter,
                    InnerRowsPerExecution: rowsPerExec,
                    TotalInnerIoOverride: totalInnerIoOverride));

            results.Add(new PhysicalPlanNode(
                PhysicalOperatorKind.NestedLoopsJoin,
                $"NestedLoopsJoin({seekPrefix}({args.RightTable.QualifiedName}.{index.Name}))",
                args.ParentGroup.EstimatedRows,
                args.ParentGroup.AverageRowBytes,
                nlCost,
                [args.LeftPlan, innerNode],
                new PhysicalPlanMetadata(JoinKind: args.Join.Kind)
                {
                    JoinPredicates = args.Join.Predicates,
                    CorrelatedInnerRowsPerExec = rowsPerExec,
                    CorrelatedDistinctOuterKeys = distinctOuter,
                })
            {
                DeliveredOrder = args.LeftPlan.DeliveredOrder,
                EqualityBoundColumns = args.LeftPlan.EqualityBoundColumns,
                IsParallel = args.Parallel,
            });
        }
    }

    private static IReadOnlyList<string> ExtractRequiredColumns(CascadesMemo memo, MemoGroup group)
    {
        foreach (var expr in group.LogicalExpressions)
        {
            if (expr.LogicalOp is LogGet get)
            {
                return get.RequiredColumns;
            }

            if (expr.Kind == MemoExprKind.Select && expr.ChildGroupIds.Count > 0)
            {
                var childCols = ExtractRequiredColumns(memo, memo.GetGroup(expr.ChildGroupIds[0]));
                if (childCols.Count > 0)
                {
                    return childCols;
                }
            }
        }

        return [];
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

        var childGoal = PhysicalProperties.CalculateChildRowGoal(childGroup.EstimatedRows, group.EstimatedRows, required.RowGoal);
        var effectiveInRows = childGoal > 0.0 && childGoal < childGroup.EstimatedRows ? childGoal : childGroup.EstimatedRows;
        var effectiveOutRows = required.RowGoal > 0.0 && required.RowGoal < group.EstimatedRows ? required.RowGoal : group.EstimatedRows;

        var orderKeys = gb.GroupByColumns.Select(c => new SortKey(c)).ToList();
        var sortedChild = OptimizeGroup(memo, childId, new PhysicalProperties(orderKeys, required.Parallel, childGoal), settings, ctx);
        var deliveredStreamOrder = (IReadOnlyList<SortKey>)orderKeys;
        if (gb.GroupByColumns.Count > 1)
        {
            var permutedOrder = FindPermutedGroupByOrder(childGroup, gb.GroupByColumns);
            if (permutedOrder is not null)
            {
                var permChild = OptimizeGroup(memo, childId, new PhysicalProperties(permutedOrder, required.Parallel, childGoal), settings, ctx);
                if (permChild is not null && (sortedChild is null || permChild.Cost.SubtreeCost < sortedChild.Cost.SubtreeCost))
                {
                    sortedChild = permChild;
                    deliveredStreamOrder = permutedOrder;
                }
            }
        }

        if (sortedChild is not null)
        {
            var streamInput = sortedChild;
            var globalInputRows = effectiveInRows;
            var globalIsParallel = required.Parallel;
            if (required.Parallel && ctx.EffectiveDop > 1)
            {
                if (gb.GroupByColumns.Count == 0)
                {
                    var localRows = Math.Max(1.0, ctx.EffectiveDop);
                    var localScalarCost = OperatorCostModel.CostStreamAggregate(
                        sortedChild.Cost, effectiveInRows, localRows, gb.HasAggregateExpressions, ctx);
                    var localScalarNode = new PhysicalPlanNode(
                        PhysicalOperatorKind.StreamAggregate,
                        "StreamAggregate(Local)",
                        localRows,
                        group.AverageRowBytes,
                        localScalarCost,
                        [sortedChild],
                        new PhysicalPlanMetadata(HasAggregateExpressions: gb.HasAggregateExpressions)
                        {
                            GroupByColumns = gb.GroupByColumns,
                        })
                    {
                        IsParallel = true,
                    };
                    streamInput = WrapWithGatherIfParallel(localScalarNode, ctx.EffectiveDop) ?? localScalarNode;
                    globalInputRows = localRows;
                    globalIsParallel = false;
                }
                else
                {
                    var partialRows = Math.Min(effectiveInRows, effectiveOutRows * ctx.EffectiveDop);
                    var localStreamCost = OperatorCostModel.CostStreamAggregate(
                        sortedChild.Cost, effectiveInRows, partialRows, gb.HasAggregateExpressions, ctx);
                    var localStreamNode = new PhysicalPlanNode(
                        PhysicalOperatorKind.StreamAggregate,
                        "StreamAggregate(Local)",
                        partialRows,
                        group.AverageRowBytes,
                        localStreamCost,
                        [sortedChild],
                        new PhysicalPlanMetadata(HasAggregateExpressions: gb.HasAggregateExpressions)
                        {
                            GroupByColumns = gb.GroupByColumns,
                        })
                    {
                        DeliveredOrder = deliveredStreamOrder,
                        IsParallel = true,
                    };
                    streamInput = WrapWithRepartitionExchange(localStreamNode, partialRows, gb.GroupByColumns.Count, ctx.EffectiveDop, isOrderPreserving: true);
                    globalInputRows = partialRows;
                }
            }

            var streamCost = OperatorCostModel.CostStreamAggregate(
                streamInput.Cost, globalInputRows, effectiveOutRows, gb.HasAggregateExpressions, ctx);
            results.Add(new PhysicalPlanNode(
                PhysicalOperatorKind.StreamAggregate,
                "StreamAggregate",
                group.EstimatedRows,
                group.AverageRowBytes,
                streamCost,
                [streamInput],
                new PhysicalPlanMetadata(HasAggregateExpressions: gb.HasAggregateExpressions)
                {
                    GroupByColumns = gb.GroupByColumns,
                })
            {
                DeliveredOrder = deliveredStreamOrder,
                IsParallel = globalIsParallel,
                ActiveRowGoal = required.RowGoal > 0.0 && required.RowGoal < group.EstimatedRows ? required.RowGoal : 0.0,
            });
        }

        if (gb.GroupByColumns.Count > 0)
        {
            var anyChild = OptimizeGroup(memo, childId, new PhysicalProperties([], required.Parallel), settings, ctx);
            if (anyChild is not null)
            {
                var useBatch = ctx.BatchModeEnabled && childGroup.EstimatedRows >= CostConstants.BatchModeRowstoreThreshold;
                if (required.Parallel && ctx.EffectiveDop > 1 && !useBatch)
                {
                    var partialRows = Math.Min(childGroup.EstimatedRows, group.EstimatedRows * ctx.EffectiveDop);
                    var localHashCost = OperatorCostModel.CostHashAggregate(
                        anyChild.Cost,
                        childGroup.EstimatedRows,
                        partialRows,
                        ctx,
                        new HashAggregateOptions(group.AverageRowBytes, gb.GroupByColumns.Count, gb.HasAggregateExpressions, BatchMode: false));
                    var localHashNode = new PhysicalPlanNode(
                        PhysicalOperatorKind.HashAggregate,
                        "HashAggregate(Local)",
                        partialRows,
                        group.AverageRowBytes,
                        localHashCost,
                        [anyChild],
                        new PhysicalPlanMetadata(KeyColumnCount: gb.GroupByColumns.Count, HasAggregateExpressions: gb.HasAggregateExpressions)
                        {
                            CompiledMemoryGrantKb = localHashCost.OwnMemoryGrantKb,
                            GroupByColumns = gb.GroupByColumns,
                        })
                    {
                        IsParallel = true,
                    };
                    var twoPhaseInput = WrapWithRepartitionExchange(localHashNode, partialRows, gb.GroupByColumns.Count, ctx.EffectiveDop, isOrderPreserving: false);
                    var twoPhaseCost = OperatorCostModel.CostHashAggregate(
                        twoPhaseInput.Cost,
                        partialRows,
                        group.EstimatedRows,
                        ctx,
                        new HashAggregateOptions(group.AverageRowBytes, gb.GroupByColumns.Count, gb.HasAggregateExpressions, BatchMode: false));
                    results.Add(new PhysicalPlanNode(
                        PhysicalOperatorKind.HashAggregate,
                        "HashAggregate",
                        group.EstimatedRows,
                        group.AverageRowBytes,
                        twoPhaseCost,
                        [twoPhaseInput],
                        new PhysicalPlanMetadata(KeyColumnCount: gb.GroupByColumns.Count, HasAggregateExpressions: gb.HasAggregateExpressions)
                        {
                            CompiledMemoryGrantKb = twoPhaseCost.OwnMemoryGrantKb,
                            GroupByColumns = gb.GroupByColumns,
                        })
                    {
                        IsParallel = true,
                        IsBatchMode = false,
                    });

                    var singlePhaseInput = WrapWithRepartitionExchange(anyChild, childGroup.EstimatedRows, gb.GroupByColumns.Count, ctx.EffectiveDop, isOrderPreserving: false);
                    var singlePhaseCost = OperatorCostModel.CostHashAggregate(
                        singlePhaseInput.Cost,
                        childGroup.EstimatedRows,
                        group.EstimatedRows,
                        ctx,
                        new HashAggregateOptions(group.AverageRowBytes, gb.GroupByColumns.Count, gb.HasAggregateExpressions, BatchMode: false));
                    results.Add(new PhysicalPlanNode(
                        PhysicalOperatorKind.HashAggregate,
                        "HashAggregate",
                        group.EstimatedRows,
                        group.AverageRowBytes,
                        singlePhaseCost,
                        [singlePhaseInput],
                        new PhysicalPlanMetadata(KeyColumnCount: gb.GroupByColumns.Count, HasAggregateExpressions: gb.HasAggregateExpressions)
                        {
                            CompiledMemoryGrantKb = singlePhaseCost.OwnMemoryGrantKb,
                            GroupByColumns = gb.GroupByColumns,
                        })
                    {
                        IsParallel = true,
                        IsBatchMode = false,
                    });
                }
                else
                {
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
                            CompiledMemoryGrantKb = hashCost.OwnMemoryGrantKb,
                            GroupByColumns = gb.GroupByColumns,
                        })
                    {
                        IsParallel = required.Parallel,
                        IsBatchMode = useBatch,
                    });
                }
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
        var leftGroup = memo.GetGroup(expr.ChildGroupIds[0]);
        var hasGoal = required.RowGoal > 0.0 && required.RowGoal < group.EstimatedRows;
        var leftGoal = hasGoal && required.RowGoal < leftGroup.EstimatedRows ? required.RowGoal : 0.0;
        var rightReached = !hasGoal || required.RowGoal > leftGroup.EstimatedRows;
        var rightGoal = hasGoal && rightReached ? Math.Max(1.0, required.RowGoal - leftGroup.EstimatedRows) : 0.0;

        var leftPlan = OptimizeGroup(memo, expr.ChildGroupIds[0], new PhysicalProperties([], required.Parallel, leftGoal), settings, ctx);
        var rightPlan = OptimizeGroup(memo, expr.ChildGroupIds[1], new PhysicalProperties([], required.Parallel, rightGoal), settings, ctx);
        if (leftPlan is null || rightPlan is null)
        {
            return [];
        }

        var dop = Math.Max(1, ctx.EffectiveDop);
        var effectiveRows = hasGoal ? Math.Max(1.0, required.RowGoal) : Math.Max(1.0, group.EstimatedRows);
        var cpu = (effectiveRows * CostConstants.TopCpuPerRow) / dop;
        var rightSubtree = rightReached ? rightPlan.Cost.SubtreeCost : 0.0;
        var rightIo = rightReached ? rightPlan.Cost.EffectiveSubtreeIoCost : 0.0;
        var rightSpill = rightReached ? rightPlan.Cost.SpillIoCost : 0.0;
        var rightGrant = rightReached ? rightPlan.Cost.MemoryGrantKb : 0.0;
        var cost = new OperatorCost(
            0.0,
            cpu,
            leftPlan.Cost.SubtreeCost + rightSubtree + cpu,
            Math.Max(leftPlan.Cost.MemoryGrantKb, rightGrant),
            leftPlan.Cost.SpillIoCost + rightSpill,
            0.0,
            leftPlan.Cost.EffectiveSubtreeIoCost + rightIo);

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
                ActiveRowGoal = hasGoal ? required.RowGoal : 0.0,
            },
        ];
    }

    private static List<PhysicalPlanNode> ImplementSort(
        CascadesMemo memo,
        MemoGroupExpr expr,
        PhysicalProperties required,
        SearchSettings settings,
        CostModelContext ctx)
    {
        var sort = (LogSort)expr.LogicalOp;
        var childGoal = required.RowGoal;
        var sorted = OptimizeGroup(memo, expr.ChildGroupIds[0], new PhysicalProperties(sort.OrderBy, required.Parallel, childGoal), settings, ctx);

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
        var isPercentTop = top.Percent is not null;
        var topRowGoal = !settings.DisableRowGoal && !isPercentTop
            ? (top.ConstantCount is > 0
                ? top.ConstantCount.Value + (top.Offset ?? 0L)
                : (top.IsVariable ? group.EstimatedRows + (top.Offset ?? 0L) : 0.0))
            : 0.0;
        var combinedGoal = required.RowGoal > 0.0 && topRowGoal > 0.0
            ? Math.Min(required.RowGoal, topRowGoal)
            : (topRowGoal > 0.0 ? topRowGoal : required.RowGoal);
        var effectiveGoal = !isPercentTop && combinedGoal > 0.0 && combinedGoal < childGroup.EstimatedRows ? combinedGoal : 0.0;
        var candidates = new List<PhysicalPlanNode>();
        var childPlan = OptimizeGroup(memo, childId, new PhysicalProperties([], required.Parallel, effectiveGoal), settings, ctx);
        if (childPlan is not null)
        {
            if (isPercentTop)
            {
                var spoolCost = OperatorCostModel.CostTableSpool(childPlan.Cost, childGroup.EstimatedRows, group.AverageRowBytes, Math.Max(1, group.AverageRowBytes / 8), ctx);
                var spooledChild = new PhysicalPlanNode(
                    PhysicalOperatorKind.TableSpool,
                    "TableSpool(Eager)",
                    childGroup.EstimatedRows,
                    group.AverageRowBytes,
                    spoolCost,
                    [childPlan],
                    new PhysicalPlanMetadata(group.SingleTable))
                {
                    DeliveredOrder = childPlan.DeliveredOrder,
                    EqualityBoundColumns = childPlan.EqualityBoundColumns,
                    IsParallel = required.Parallel,
                };
                var pctTopCost = OperatorCostModel.CostTop(spooledChild.Cost, group.EstimatedRows, top.Offset ?? 0L, ctx);
                candidates.Add(new PhysicalPlanNode(
                    PhysicalOperatorKind.Top,
                    "Top",
                    group.EstimatedRows,
                    group.AverageRowBytes,
                    pctTopCost,
                    [spooledChild],
                    new PhysicalPlanMetadata(TopN: top.ConstantCount) { Offset = top.Offset, IsPercentTop = true, IsVariableTop = top.IsVariable })
                {
                    DeliveredOrder = spooledChild.DeliveredOrder,
                    EqualityBoundColumns = spooledChild.EqualityBoundColumns,
                    IsParallel = required.Parallel,
                });
            }
            else if (childPlan.Kind == PhysicalOperatorKind.Sort && top.ConstantCount is > 0 && !top.WithTies)
            {
                var grandChild = childPlan.Children[0];
                var effectiveTopN = top.ConstantCount.Value + (top.Offset ?? 0L);
                var useBatch = ctx.BatchModeEnabled && HasBatchModeDriver(grandChild);
                var topNSortCost = OperatorCostModel.CostSort(
                    grandChild.Cost,
                    childGroup.EstimatedRows,
                    group.AverageRowBytes,
                    ctx,
                    new SortOptions(IsTopNSort: true, TopN: effectiveTopN, BatchMode: useBatch));

                var topNSort = childPlan with
                {
                    Cost = topNSortCost,
                    Metadata = childPlan.Details with { IsTopNSort = true, TopN = effectiveTopN, CompiledMemoryGrantKb = topNSortCost.OwnMemoryGrantKb },
                    IsBatchMode = useBatch,
                };

                var topCost = OperatorCostModel.CostTop(topNSort.Cost, group.EstimatedRows, top.Offset ?? 0L, ctx);
                candidates.Add(new PhysicalPlanNode(
                    PhysicalOperatorKind.Top,
                    "Top",
                    group.EstimatedRows,
                    group.AverageRowBytes,
                    topCost,
                    [topNSort],
                    new PhysicalPlanMetadata(TopN: top.ConstantCount) { Offset = top.Offset, IsPercentTop = top.Percent is not null, IsVariableTop = top.IsVariable })
                {
                    DeliveredOrder = topNSort.DeliveredOrder,
                    EqualityBoundColumns = topNSort.EqualityBoundColumns,
                    IsParallel = required.Parallel,
                });
            }
            else
            {
                var globalTopInput = childPlan;
                var globalTopIsParallel = required.Parallel;
                if (childPlan.IsParallel && ctx.EffectiveDop > 1 && top.ConstantCount is > 0 && !top.WithTies)
                {
                    var localTopCount = top.ConstantCount.Value + (top.Offset ?? 0L);
                    var localTopCost = OperatorCostModel.CostTop(childPlan.Cost, localTopCount, 0L, ctx);
                    var localTop = new PhysicalPlanNode(
                        PhysicalOperatorKind.Top,
                        "Top(Local)",
                        Math.Min(childGroup.EstimatedRows, localTopCount * ctx.EffectiveDop),
                        group.AverageRowBytes,
                        localTopCost,
                        [childPlan],
                        new PhysicalPlanMetadata(TopN: localTopCount) { IsVariableTop = top.IsVariable })
                    {
                        DeliveredOrder = childPlan.DeliveredOrder,
                        EqualityBoundColumns = childPlan.EqualityBoundColumns,
                        IsParallel = true,
                    };
                    globalTopInput = WrapWithGatherIfParallel(localTop, ctx.EffectiveDop, preserveOrder: localTop.DeliveredOrder.Count > 0) ?? localTop;
                    globalTopIsParallel = false;
                }

                var regularTopCost = OperatorCostModel.CostTop(globalTopInput.Cost, group.EstimatedRows, top.Offset ?? 0L, ctx);
                candidates.Add(new PhysicalPlanNode(
                    PhysicalOperatorKind.Top,
                    "Top",
                    group.EstimatedRows,
                    group.AverageRowBytes,
                    regularTopCost,
                    [globalTopInput],
                    new PhysicalPlanMetadata(TopN: top.ConstantCount) { Offset = top.Offset, IsPercentTop = top.Percent is not null, IsVariableTop = top.IsVariable })
                {
                    DeliveredOrder = globalTopInput.DeliveredOrder,
                    EqualityBoundColumns = globalTopInput.EqualityBoundColumns,
                    IsParallel = globalTopIsParallel,
                });
            }
        }

        if (top.ConstantCount is > 0 && !top.WithTies)
        {
            var sortExpr = childGroup.LogicalExpressions.FirstOrDefault(e => e.Kind == MemoExprKind.Sort);
            if (sortExpr is not null && sortExpr.LogicalOp is LogSort logSort)
            {
                var sortChildId = sortExpr.ChildGroupIds[0];
                var sortChildGroup = memo.GetGroup(sortChildId);
                var unorderedChild = OptimizeGroup(memo, sortChildId, new PhysicalProperties([], required.Parallel, 0.0), settings, ctx);
                if (unorderedChild is not null)
                {
                    var effectiveTopN = top.ConstantCount.Value + (top.Offset ?? 0L);
                    var useBatch = ctx.BatchModeEnabled && HasBatchModeDriver(unorderedChild);
                    var topNSortCost = OperatorCostModel.CostSort(
                        unorderedChild.Cost,
                        sortChildGroup.EstimatedRows,
                        group.AverageRowBytes,
                        ctx,
                        new SortOptions(IsTopNSort: true, TopN: effectiveTopN, BatchMode: useBatch));
                    var topNSort = new PhysicalPlanNode(
                        PhysicalOperatorKind.Sort,
                        "Sort",
                        Math.Min(effectiveTopN, sortChildGroup.EstimatedRows),
                        group.AverageRowBytes,
                        topNSortCost,
                        [unorderedChild],
                        new PhysicalPlanMetadata(IsTopNSort: true, TopN: effectiveTopN)
                        {
                            CompiledMemoryGrantKb = topNSortCost.OwnMemoryGrantKb,
                        })
                    {
                        DeliveredOrder = logSort.OrderBy,
                        IsParallel = required.Parallel,
                        IsBatchMode = useBatch,
                    };
                    var topCost = OperatorCostModel.CostTop(topNSort.Cost, group.EstimatedRows, top.Offset ?? 0L, ctx);
                    candidates.Add(new PhysicalPlanNode(
                        PhysicalOperatorKind.Top,
                        "Top",
                        group.EstimatedRows,
                        group.AverageRowBytes,
                        topCost,
                        [topNSort],
                        new PhysicalPlanMetadata(TopN: top.ConstantCount) { Offset = top.Offset })
                    {
                        DeliveredOrder = logSort.OrderBy,
                        IsParallel = required.Parallel,
                    });
                }
            }
        }

        return candidates;
    }

    private static PhysicalPlanNode EnforceRequiredOrder(
        PhysicalPlanNode plan,
        IReadOnlyList<SortKey> requiredOrder,
        CostModelContext ctx)
    {
        var allowBackward = !plan.IsParallel && CanScanBackward(plan);
        if (PhysicalProperties.OrderSatisfies(plan.DeliveredOrder, requiredOrder, plan.EqualityBoundColumns, allowBackward, plan.EquivalentColumns))
        {
            return plan;
        }

        var useBatch = ctx.BatchModeEnabled && HasBatchModeDriver(plan);
        var sortCost = OperatorCostModel.CostSort(plan.Cost, plan.EstimatedRows, plan.AverageRowBytes, ctx, new SortOptions(BatchMode: useBatch));
        return new PhysicalPlanNode(
            PhysicalOperatorKind.Sort,
            "Sort",
            plan.EstimatedRows,
            plan.AverageRowBytes,
            sortCost,
            [plan],
            new PhysicalPlanMetadata { CompiledMemoryGrantKb = sortCost.OwnMemoryGrantKb })
        {
            DeliveredOrder = requiredOrder,
            IsParallel = plan.IsParallel,
            IsBatchMode = useBatch,
        };
    }

    private static bool CanScanBackward(PhysicalPlanNode plan) =>
        plan.Kind is PhysicalOperatorKind.ClusteredIndexScan
            or PhysicalOperatorKind.ClusteredIndexSeek
            or PhysicalOperatorKind.IndexScan
            or PhysicalOperatorKind.IndexSeek
        || (plan.Kind == PhysicalOperatorKind.NestedLoopsJoin && plan.Children.Count > 0 && CanScanBackward(plan.Children[0]))
        || (plan.Kind == PhysicalOperatorKind.Filter && plan.Children.Count > 0 && CanScanBackward(plan.Children[0]));

    private static bool HasBatchModeDriver(PhysicalPlanNode plan)
    {
        if (plan.IsBatchMode)
        {
            return true;
        }

        foreach (var child in plan.Children)
        {
            if (HasBatchModeDriver(child))
            {
                return true;
            }
        }

        return false;
    }

    private static PhysicalPlanNode? WrapWithGatherIfParallel(PhysicalPlanNode? plan, int dop, bool preserveOrder = false)
    {
        if (plan is null || !plan.IsParallel || dop <= 1)
        {
            return plan;
        }

        var orderPreserving = preserveOrder && plan.DeliveredOrder.Count > 0;
        var exchangeCost = OperatorCostModel.CostExchange(
            plan.Cost,
            plan.EstimatedRows,
            plan.AverageRowBytes,
            4,
            dop,
            new ExchangeOptions(IsOrderPreserving: orderPreserving));
        return new PhysicalPlanNode(
            PhysicalOperatorKind.ParallelExchange,
            "Parallelism(GatherStreams)",
            plan.EstimatedRows,
            plan.AverageRowBytes,
            exchangeCost,
            [plan])
        {
            DeliveredOrder = orderPreserving ? plan.DeliveredOrder : [],
            IsParallel = false,
            ActiveRowGoal = plan.ActiveRowGoal,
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

    private sealed record SeekPrefixResult(
        List<IFilterPredicate> SeekConjuncts,
        List<IFilterPredicate> ResidualConjuncts,
        HashSet<string> EqualityBoundColumns,
        HashSet<string> MatchedColumns);

    private static SeekPrefixResult ExtractIndexSeekPrefix(IFilterPredicate predicate, CatalogIndex index)
    {
        var conjuncts = FlattenAndConjuncts(predicate);
        var seekConjuncts = new List<IFilterPredicate>();
        var eqBound = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var matchedCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var usedIndices = new HashSet<int>();

        foreach (var colName in index.KeyColumns)
        {
            var foundEquality = false;
            for (var i = 0; i < conjuncts.Count; i++)
            {
                if (usedIndices.Contains(i))
                {
                    continue;
                }

                if (IsEqualityOrInOnColumn(conjuncts[i], colName, out var isSingleEquality))
                {
                    seekConjuncts.Add(conjuncts[i]);
                    usedIndices.Add(i);
                    if (isSingleEquality)
                    {
                        eqBound.Add(colName);
                    }

                    matchedCols.Add(colName);
                    foundEquality = true;
                    break;
                }
            }

            if (foundEquality)
            {
                continue;
            }

            var foundRange = false;
            for (var i = 0; i < conjuncts.Count; i++)
            {
                if (usedIndices.Contains(i))
                {
                    continue;
                }

                if (IsSargableRangeOrInOnColumn(conjuncts[i], colName))
                {
                    seekConjuncts.Add(conjuncts[i]);
                    usedIndices.Add(i);
                    matchedCols.Add(colName);
                    foundRange = true;
                }
            }

            if (!foundRange || foundRange)
            {
                break;
            }
        }

        var residualConjuncts = new List<IFilterPredicate>();
        for (var i = 0; i < conjuncts.Count; i++)
        {
            if (!usedIndices.Contains(i))
            {
                residualConjuncts.Add(conjuncts[i]);
            }
        }

        return new SeekPrefixResult(seekConjuncts, residualConjuncts, eqBound, matchedCols);
    }

    private static List<SortKey>? FindPermutedGroupByOrder(MemoGroup childGroup, IReadOnlyList<string> groupByColumns)
    {
        if (childGroup.SingleTable is not { } table)
        {
            return null;
        }

        var gbSet = groupByColumns.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var index in table.Indexes)
        {
            if (!IsBTreeIndex(index) || index.KeyColumns.Count < gbSet.Count)
            {
                continue;
            }

            var matches = true;
            for (var i = 0; i < gbSet.Count; i++)
            {
                if (!gbSet.Contains(index.KeyColumns[i]))
                {
                    matches = false;
                    break;
                }
            }

            if (matches)
            {
                var keys = new List<SortKey>(gbSet.Count);
                for (var i = 0; i < gbSet.Count; i++)
                {
                    var desc = i < index.KeyColumnIsDescending.Count && index.KeyColumnIsDescending[i];
                    keys.Add(new SortKey(index.KeyColumns[i], desc));
                }

                return keys;
            }
        }

        return null;
    }

    private static bool IsBTreeIndex(CatalogIndex index) =>
        !index.IsDisabled
        && !index.IsColumnstore
        && !index.IsXmlIndex
        && !index.IsSpatialIndex
        && !index.IsJsonIndex
        && !index.IsVectorIndex;

    private static bool IsEqualityOrInOnColumn(IFilterPredicate predicate, string columnName, out bool isSingleEquality)
    {
        switch (predicate)
        {
            case ColumnComparisonPredicate { Operator: ComparisonOperator.Equal } cmp
                when string.Equals(cmp.ColumnName, columnName, StringComparison.OrdinalIgnoreCase):
                isSingleEquality = true;
                return true;
            case ColumnNullPredicate { IsNotNull: false } nullPred
                when string.Equals(nullPred.ColumnName, columnName, StringComparison.OrdinalIgnoreCase):
                isSingleEquality = true;
                return true;
            case ColumnInListPredicate { IsNot: false, Values.Count: >= 1 } inList
                when string.Equals(inList.ColumnName, columnName, StringComparison.OrdinalIgnoreCase):
                isSingleEquality = inList.Values.Count == 1;
                return true;
            default:
                isSingleEquality = false;
                return false;
        }
    }

    private static bool IsSargableRangeOrInOnColumn(IFilterPredicate predicate, string columnName) =>
        predicate switch
        {
            ColumnComparisonPredicate cmp when cmp.Operator != ComparisonOperator.NotEqual
                => string.Equals(cmp.ColumnName, columnName, StringComparison.OrdinalIgnoreCase),
            ColumnBetweenPredicate btw
                => string.Equals(btw.ColumnName, columnName, StringComparison.OrdinalIgnoreCase),
            ColumnInListPredicate { IsNot: false } inList
                => string.Equals(inList.ColumnName, columnName, StringComparison.OrdinalIgnoreCase),
            ColumnNullPredicate { IsNotNull: true } nullPred
                => string.Equals(nullPred.ColumnName, columnName, StringComparison.OrdinalIgnoreCase),
            ColumnLikePredicate { IsNot: false, IsUnknownPattern: false } likePred
                => string.Equals(likePred.ColumnName, columnName, StringComparison.OrdinalIgnoreCase)
                   && HasLiteralLikePrefix(likePred.Pattern),
            OrFilterPredicate { Children.Count: > 0 } orPred
                => orPred.Children.All(arm => IsEqualityOrInOnColumn(arm, columnName, out _) || IsSargableRangeOrInOnColumn(arm, columnName)),
            _ => false,
        };

    private static bool HasLiteralLikePrefix(string? pattern) =>
        !string.IsNullOrEmpty(pattern) && pattern.IndexOfAny(['%', '_', '[']) != 0;

    private static IFilterPredicate? CombineConjuncts(List<IFilterPredicate> conjuncts) =>
        conjuncts.Count switch
        {
            0 => null,
            1 => conjuncts[0],
            _ => new AndFilterPredicate(conjuncts),
        };

    private static bool IsPredicateCoveredByIndex(CatalogTable table, CatalogIndex index, IFilterPredicate pred)
    {
        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectPredicateColumns(pred, cols);
        return cols.Count > 0 && IndexCovers(table, index, cols.ToList());
    }

    private static bool IsPromisingBatchModeBinaryJoin(
        JoinImplementArgs args,
        double effectiveProbeRows,
        CostModelContext ctx)
    {
        if (!ctx.BatchModeEnabled)
        {
            return false;
        }

        var leftRows = args.LeftGroup.EstimatedRows;
        var maxRows = Math.Max(leftRows, effectiveProbeRows);
        if (maxRows < CostConstants.BatchModeRowstoreThreshold)
        {
            return false;
        }

        if (args.Group.TableCount >= 3)
        {
            return true;
        }

        var minRows = Math.Min(leftRows, effectiveProbeRows);
        if (minRows < CostConstants.BatchModeRowstoreThreshold && args.EqPreds.Count > 0)
        {
            var largeGroup = leftRows >= effectiveProbeRows ? args.LeftGroup : args.RightGroup;
            var largeJoinCols = leftRows >= effectiveProbeRows
                ? args.EqPreds.Select(p => p.LeftColumnName).ToHashSet(StringComparer.OrdinalIgnoreCase)
                : args.EqPreds.Select(p => p.RightColumnName).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (largeGroup.SingleTable is { } largeTable
                && largeTable.Indexes.Any(idx => IsBTreeIndex(idx) && !idx.IsFiltered && idx.KeyColumns.Count > 0 && largeJoinCols.Contains(idx.KeyColumns[0])))
            {
                return false;
            }
        }

        return true;
    }
}
