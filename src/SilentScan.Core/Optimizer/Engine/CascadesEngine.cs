using System.Globalization;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Core.Optimizer.Engine;

public static class CascadesEngine
{
    private const int MaxExplorationExprsPerGroup = 64;
    private const int MaxOptimizationTasks = 20_000;
    private const double Search0StopThreshold = 0.2;
    private const double Search1StopThreshold = 1.0;

    private abstract record OptTask;

    private sealed record ExploreGroupTask(int GroupId, EngineStage Stage) : OptTask;

    private sealed record ExploreExprTask(int GroupId, EngineGroupExpr Expr, EngineStage Stage) : OptTask;

    private sealed record OptimizeGroupTask(int GroupId, RequiredProperties Required, EngineStage Stage, double UpperBound) : OptTask;

    public static OptimizationResult Optimize(
        SelectStatement statement,
        DatabaseCatalog catalog,
        CardinalityModelOptions ceOptions,
        CostModelContext costContext,
        EngineRuleRegistry? registry = null)
    {
        ArgumentNullException.ThrowIfNull(statement);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(ceOptions);
        ArgumentNullException.ThrowIfNull(costContext);

        var bound = SqlAlgebrizer.Bind(statement, catalog);
        var normalized = QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog);
        return OptimizeRelOp(normalized, bound.ColRefs, ceOptions, costContext, registry, bound.QueryHints, catalog);
    }

    public static OptimizationResult OptimizeRelOp(
        RelOp rootOp,
        ColRefTable colRefs,
        CardinalityModelOptions ceOptions,
        CostModelContext costContext,
        EngineRuleRegistry? registry = null,
        IReadOnlyList<OptimizerHint>? hints = null,
        DatabaseCatalog? catalog = null)
    {
        ArgumentNullException.ThrowIfNull(rootOp);
        ArgumentNullException.ThrowIfNull(colRefs);
        ArgumentNullException.ThrowIfNull(ceOptions);
        ArgumentNullException.ThrowIfNull(costContext);

        if (FindUnmodeledReason(rootOp) is { } unmodeledReason)
        {
            return new OptimizationResult(null, OptimizationStage.Unmodeled, true, unmodeledReason);
        }

        var activeRegistry = registry ?? EngineRuleRegistry.CreateDefault();
        var memo = new EngineMemo(colRefs, catalog);
        var rootGroupId = memo.InsertRelOp(rootOp, ceOptions);
        var rootGroup = memo.GetGroup(rootGroupId);

        var effectiveHints = hints ?? [];
        var hintList = effectiveHints as IList<OptimizerHint> ?? [.. effectiveHints];
        var forceHash = HasJoinHint(effectiveHints, OptimizerHintKind.HashJoin);
        var forceMerge = HasJoinHint(effectiveHints, OptimizerHintKind.MergeJoin);
        var forceLoop = HasJoinHint(effectiveHints, OptimizerHintKind.LoopJoin);
        var forceOrder = HasJoinHint(effectiveHints, OptimizerHintKind.ForceOrder);
        var forceOrderGroup = HasJoinHint(effectiveHints, OptimizerHintKind.OrderGroup);
        var forceHashGroup = HasJoinHint(effectiveHints, OptimizerHintKind.HashGroup);
        var disableRowGoal = StatementHints.UsesHint(hintList, "DISABLE_OPTIMIZER_ROWGOAL")
            || StatementHints.QueryTraceOnFlags(hintList).Contains(4138);
        var preferParallel = StatementHints.UsesHint(hintList, "ENABLE_PARALLEL_PLAN_PREFERENCE")
            || StatementHints.QueryTraceOnFlags(hintList).Contains(8649);
        var rootRowGoal = disableRowGoal ? 0.0 : ExtractFastRowGoal(effectiveHints);

        var rootSerialReq = new RequiredProperties(EquatableList<ColRefSortKey>.Empty, Parallel: false, RowGoal: rootRowGoal);

        if (!forceHash && !forceMerge && !forceLoop && rootGroup.TableCount < 2
            && !StatementHints.QueryTraceOnFlags(hintList).Contains(8757)
            && IsTrivialPlanEligible(rootOp))
        {
            var trivialCtx = costContext with { EffectiveDop = 1 };
            var trivialPlan = RunOptimizeTasks(
                memo, rootGroupId, rootSerialReq, EngineStage.TrivialPlan, ceOptions, trivialCtx,
                activeRegistry, allowJoinCommute: false, allowBushy: false, allowMergeJoin: false,
                forceHash: false, forceMerge: false, forceLoop: false, disableRowGoal: disableRowGoal,
                forceOrderGroup: forceOrderGroup, forceHashGroup: forceHashGroup);
            if (trivialPlan is not null && trivialPlan.Node.Cost.SubtreeCost < 0.1 && trivialPlan.Node.Cost.SubtreeCost <= costContext.CostThresholdForParallelism)
            {
                return new OptimizationResult(trivialPlan.Node, OptimizationStage.TrivialPlan, false);
            }
        }

        DeliveredPlan? bestPlan = null;
        var completedStage = OptimizationStage.Search1Serial;

        if (rootGroup.TableCount >= 3)
        {
            RunExploreTasks(memo, rootGroupId, EngineStage.Search0, ceOptions, costContext, activeRegistry, allowJoinCommute: false, allowBushy: false);
            bestPlan = RunOptimizeTasks(
                memo, rootGroupId, rootSerialReq, EngineStage.Search0, ceOptions, costContext with { EffectiveDop = 1 },
                activeRegistry, allowJoinCommute: false, allowBushy: false, allowMergeJoin: false,
                forceHash, forceMerge, forceLoop, disableRowGoal: disableRowGoal,
                forceOrderGroup: forceOrderGroup, forceHashGroup: forceHashGroup);
            completedStage = OptimizationStage.Search0;
            if (bestPlan is not null && bestPlan.Node.Cost.SubtreeCost <= Search0StopThreshold)
            {
                return new OptimizationResult(bestPlan.Node, completedStage, false);
            }
        }

        var commute = !forceOrder;
        RunExploreTasks(memo, rootGroupId, EngineStage.Search1, ceOptions, costContext, activeRegistry, allowJoinCommute: commute, allowBushy: false);

        var search1Serial = RunOptimizeTasks(
            memo, rootGroupId, rootSerialReq, EngineStage.Search1, ceOptions, costContext with { EffectiveDop = 1 },
            activeRegistry, allowJoinCommute: commute, allowBushy: false, allowMergeJoin: true,
            forceHash, forceMerge, forceLoop, disableRowGoal: disableRowGoal,
            forceOrderGroup: forceOrderGroup, forceHashGroup: forceHashGroup);
        if (search1Serial is not null && (bestPlan is null || search1Serial.Node.Cost.SubtreeCost < bestPlan.Node.Cost.SubtreeCost))
        {
            bestPlan = search1Serial;
            completedStage = OptimizationStage.Search1Serial;
        }

        var parallelAllowed = costContext.EffectiveDop > 1
            && Costing.EngineCostingPipeline.EvaluateParallelEligibility(rootOp, catalog ?? new Catalog.DatabaseCatalog(), costContext, effectiveHints) == Costing.EngineNonParallelReason.None;

        if (parallelAllowed
            && (preferParallel || (bestPlan is not null && bestPlan.Node.Cost.SubtreeCost > costContext.CostThresholdForParallelism)))
        {
            var rootParallelReq = rootSerialReq with { Parallel = true };
            var search1Parallel = RunOptimizeTasks(
                memo, rootGroupId, rootParallelReq, EngineStage.Search1, ceOptions, costContext,
                activeRegistry, allowJoinCommute: commute, allowBushy: false, allowMergeJoin: true,
                forceHash, forceMerge, forceLoop, disableRowGoal: disableRowGoal,
                forceOrderGroup: forceOrderGroup, forceHashGroup: forceHashGroup);
            if (search1Parallel is not null && (bestPlan is null || search1Parallel.Node.Cost.SubtreeCost < bestPlan.Node.Cost.SubtreeCost))
            {
                bestPlan = search1Parallel;
                completedStage = OptimizationStage.Search1Parallel;
            }
        }

        if (bestPlan is not null && bestPlan.Node.Cost.SubtreeCost <= Search1StopThreshold)
        {
            return new OptimizationResult(bestPlan.Node, completedStage, false);
        }

        RunExploreTasks(memo, rootGroupId, EngineStage.Search2, ceOptions, costContext, activeRegistry, allowJoinCommute: commute, allowBushy: commute);
        var search2Serial = RunOptimizeTasks(
            memo, rootGroupId, rootSerialReq, EngineStage.Search2, ceOptions, costContext with { EffectiveDop = 1 },
            activeRegistry, allowJoinCommute: commute, allowBushy: commute, allowMergeJoin: true,
            forceHash, forceMerge, forceLoop, disableRowGoal: disableRowGoal,
            forceOrderGroup: forceOrderGroup, forceHashGroup: forceHashGroup);
        if (search2Serial is not null && (bestPlan is null || search2Serial.Node.Cost.SubtreeCost < bestPlan.Node.Cost.SubtreeCost))
        {
            bestPlan = search2Serial;
            completedStage = OptimizationStage.Search2;
        }

        if (parallelAllowed
            && (preferParallel || (bestPlan is not null && bestPlan.Node.Cost.SubtreeCost > costContext.CostThresholdForParallelism)))
        {
            var rootParallelReq = rootSerialReq with { Parallel = true };
            var search2Parallel = RunOptimizeTasks(
                memo, rootGroupId, rootParallelReq, EngineStage.Search2, ceOptions, costContext,
                activeRegistry, allowJoinCommute: commute, allowBushy: commute, allowMergeJoin: true,
                forceHash, forceMerge, forceLoop, disableRowGoal: disableRowGoal,
                forceOrderGroup: forceOrderGroup, forceHashGroup: forceHashGroup);
            if (search2Parallel is not null && (bestPlan is null || search2Parallel.Node.Cost.SubtreeCost < bestPlan.Node.Cost.SubtreeCost))
            {
                bestPlan = search2Parallel;
                completedStage = OptimizationStage.Search2;
            }
        }

        return new OptimizationResult(
            bestPlan?.Node,
            completedStage,
            bestPlan is null,
            bestPlan is null ? "No valid physical plan found." : null);
    }

    private static void RunExploreTasks(
        EngineMemo memo,
        int rootGroupId,
        EngineStage stage,
        CardinalityModelOptions ceOptions,
        CostModelContext costContext,
        EngineRuleRegistry registry,
        bool allowJoinCommute,
        bool allowBushy)
    {
        var stack = new Stack<OptTask>();
        var exploredGroups = new HashSet<int>();
        stack.Push(new ExploreGroupTask(rootGroupId, stage));
        var taskCount = 0;

        while (stack.Count > 0 && taskCount < MaxOptimizationTasks)
        {
            taskCount++;
            switch (stack.Pop())
            {
                case ExploreGroupTask eg:
                {
                    if (!exploredGroups.Add(eg.GroupId))
                    {
                        continue;
                    }

                    var group = memo.GetGroup(eg.GroupId);
                    for (var i = group.Expressions.Count - 1; i >= 0; i--)
                    {
                        stack.Push(new ExploreExprTask(eg.GroupId, group.Expressions[i], eg.Stage));
                    }

                    break;
                }

                case ExploreExprTask ee:
                {
                    foreach (var childId in ee.Expr.ChildGroupIds)
                    {
                        if (!exploredGroups.Contains(childId))
                        {
                            stack.Push(new ExploreGroupTask(childId, ee.Stage));
                        }
                    }

                    var ruleCtx = new EngineRuleContext(
                        memo, ee.GroupId, ee.Stage, ceOptions, costContext,
                        RequiredProperties.AnySerial, allowJoinCommute, allowBushy, allowMergeJoin: true,
                        forceHash: false, forceMerge: false, forceLoop: false,
                        (_, _) => null);

                    var group = memo.GetGroup(ee.GroupId);
                    foreach (var rule in registry.GetMatchingRules(ee.Expr, EngineRuleKind.Exploration, ee.Stage, ruleCtx))
                    {
                        if (!memo.MarkRuleFired(ee.GroupId, ee.Expr, rule.RuleId, ee.Stage))
                        {
                            continue;
                        }

                        foreach (var sub in rule.Apply(ee.Expr, ruleCtx))
                        {
                            if (sub.LogicalExpr is { } newExpr && group.Expressions.Count < MaxExplorationExprsPerGroup)
                            {
                                if (group.TryAddExpression(newExpr))
                                {
                                    foreach (var newChildId in newExpr.ChildGroupIds)
                                    {
                                        if (!exploredGroups.Contains(newChildId))
                                        {
                                            stack.Push(new ExploreGroupTask(newChildId, ee.Stage));
                                        }
                                    }

                                    stack.Push(new ExploreExprTask(ee.GroupId, newExpr, ee.Stage));
                                }
                            }
                        }
                    }

                    break;
                }
            }
        }
    }

    private static DeliveredPlan? RunOptimizeTasks(
        EngineMemo memo,
        int rootGroupId,
        RequiredProperties rootRequired,
        EngineStage stage,
        CardinalityModelOptions ceOptions,
        CostModelContext costContext,
        EngineRuleRegistry registry,
        bool allowJoinCommute,
        bool allowBushy,
        bool allowMergeJoin,
        bool forceHash,
        bool forceMerge,
        bool forceLoop,
        bool disableRowGoal = false,
        bool forceOrderGroup = false,
        bool forceHashGroup = false)
    {
        var active = new HashSet<(int GroupId, RequiredProperties Required, EngineStage Stage)>();
        var taskBudget = 0;

        DeliveredPlan? OptimizeGroup(int groupId, RequiredProperties required, double upperBound)
        {
            if (taskBudget++ >= MaxOptimizationTasks)
            {
                return null;
            }

            var group = memo.GetGroup(groupId);
            var winnerKey = (required, stage);
            if (group.Winners.TryGetValue(winnerKey, out var cached) && cached.IsComplete)
            {
                return cached.Plan is not null
                    ? new DeliveredPlan(
                        cached.Plan,
                        cached.DeliveredOrder ?? required.RequiredOrder,
                        cached.EqualityBound ?? ColRefSet.Empty,
                        cached.Plan.IsParallel,
                        cached.Plan.IsBatchMode)
                    : null;
            }

            var cycleKey = (groupId, required, stage);
            if (!active.Add(cycleKey))
            {
                return null;
            }

            DeliveredPlan? best = null;
            var bestCost = upperBound;

            try
            {
                var exprs = group.Expressions.ToList();
                foreach (var expr in exprs)
                {
                    var ruleCtx = new EngineRuleContext(
                        memo,
                        groupId,
                        stage,
                        ceOptions,
                        costContext,
                        required,
                        allowJoinCommute,
                        allowBushy,
                        allowMergeJoin,
                        forceHash,
                        forceMerge,
                        forceLoop,
                        (childId, childReq) => OptimizeGroup(childId, childReq, bestCost),
                        disableRowGoal,
                        forceOrderGroup,
                        forceHashGroup);

                    foreach (var rule in registry.GetMatchingRules(expr, EngineRuleKind.Implementation, stage, ruleCtx))
                    {
                        foreach (var sub in rule.Apply(expr, ruleCtx))
                        {
                            if (sub.PhysicalPlan is not { } candidate)
                            {
                                continue;
                            }

                            var enforced = EnginePropertyEnforcer.Enforce(
                                candidate, required, group.Properties.EquivalenceClasses, memo.ColRefs, costContext);
                            if (enforced.Node.Cost.SubtreeCost < bestCost)
                            {
                                best = enforced;
                                bestCost = enforced.Node.Cost.SubtreeCost;
                            }
                        }
                    }
                }
            }
            finally
            {
                active.Remove(cycleKey);
            }

            if (best is not null)
            {
                group.Winners[winnerKey] = new EngineWinner(
                    best.Node,
                    bestCost,
                    IsComplete: true,
                    DeliveredOrder: best.DeliveredOrder,
                    EqualityBound: best.EqualityBound);
            }

            return best;
        }

        return OptimizeGroup(rootGroupId, rootRequired, double.PositiveInfinity);
    }

    private static string? FindUnmodeledReason(RelOp op) => op switch
    {
        RelUnmodeled u => u.Reason,
        RelSelect s => FindUnmodeledReason(s.Child),
        RelProject p => FindUnmodeledReason(p.Child),
        RelSort so => FindUnmodeledReason(so.Child),
        RelTop t => FindUnmodeledReason(t.Child),
        RelGroupBy g => FindUnmodeledReason(g.Child),
        RelSequenceProject sq => FindUnmodeledReason(sq.Child),
        RelSpool sp => FindUnmodeledReason(sp.Child),
        RelJoin j => FindUnmodeledReason(j.Left) ?? FindUnmodeledReason(j.Right),
        RelUnionAll ua => FindUnmodeledReason(ua.Left) ?? FindUnmodeledReason(ua.Right),
        _ => null,
    };

    private static bool IsTrivialPlanEligible(RelOp op) => op switch
    {
        RelGet get => get.Table.Indexes.Count(i => !i.IsDisabled) <= 1,
        RelConstTableGet => true,
        RelSelect sel => IsTrivialPlanEligible(sel.Child),
        RelProject proj => IsTrivialPlanEligible(proj.Child),
        RelSort sort => IsTrivialPlanEligible(sort.Child),
        RelTop top => IsTrivialPlanEligible(top.Child),
        RelGroupBy { GroupByCols.Count: 0, HasAggregateExpressions: true } gb => IsTrivialPlanEligible(gb.Child),
        _ => false,
    };

    private static bool HasJoinHint(IReadOnlyList<OptimizerHint> hints, OptimizerHintKind kind)
    {
        for (var i = 0; i < hints.Count; i++)
        {
            if (hints[i].HintKind == kind)
            {
                return true;
            }
        }

        return false;
    }

    private static double ExtractFastRowGoal(IReadOnlyList<OptimizerHint> hints)
    {
        for (var i = 0; i < hints.Count; i++)
        {
            if (hints[i] is LiteralOptimizerHint { HintKind: OptimizerHintKind.Fast } fast
                && fast.Value is IntegerLiteral intLit
                && long.TryParse(intLit.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n)
                && n > 0)
            {
                return n;
            }
        }

        return 0.0;
    }
}
