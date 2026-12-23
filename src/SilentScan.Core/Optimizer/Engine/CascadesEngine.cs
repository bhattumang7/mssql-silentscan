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

    private interface IOptTask;

    private sealed record ExploreGroupTask(int GroupId, EngineStages Stage) : IOptTask;

    private sealed record ExploreExprTask(int GroupId, EngineGroupExpr Expr, EngineStages Stage, bool InputsExplored = false) : IOptTask;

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
        try
        {
            return OptimizeRelOpCore(rootOp, colRefs, ceOptions, costContext, registry, hints, catalog);
        }
        catch (Cardinality.UnmodeledEstimateException ex)
        {
            return new OptimizationResult(null, OptimizationStage.Unmodeled, true, ex.Message);
        }
    }

    private static OptimizationResult OptimizeRelOpCore(
        RelOp rootOp,
        ColRefTable colRefs,
        CardinalityModelOptions ceOptions,
        CostModelContext costContext,
        EngineRuleRegistry? registry,
        IReadOnlyList<OptimizerHint>? hints,
        DatabaseCatalog? catalog)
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
        var memo = new EngineMemo(colRefs, catalog) { ExpandNAryJoins = !HasJoinHint(hints ?? [], OptimizerHintKind.ForceOrder) && Environment.GetEnvironmentVariable("SS_NARY") is not null };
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
        var noPerformanceSpool = HasJoinHint(effectiveHints, OptimizerHintKind.NoPerformanceSpool);
        var disableRowGoal = StatementHints.UsesHint(hintList, "DISABLE_OPTIMIZER_ROWGOAL")
            || StatementHints.QueryTraceOnFlags(hintList).Contains(4138);
        var preferParallel = StatementHints.UsesHint(hintList, "ENABLE_PARALLEL_PLAN_PREFERENCE")
            || StatementHints.QueryTraceOnFlags(hintList).Contains(8649);
        var rootRowGoal = disableRowGoal ? 0.0 : ExtractFastRowGoal(effectiveHints);

        var rootSerialReq = new RequiredProperties(EquatableList<ColRefSortKey>.Empty, Parallel: false, RowGoal: rootRowGoal);

        if (!forceHash && !forceMerge && !forceLoop && rootGroup.TableCount < 2
            && !StatementHints.QueryTraceOnFlags(hintList).Contains(8757)
            && TrivialPlanEligibility.Evaluate(rootOp, colRefs, catalog?.IdentifierComparer ?? StringComparer.OrdinalIgnoreCase) == TrivialPlanVerdict.Eligible)
        {
            var trivialCtx = costContext with { EffectiveDop = 1 };
            var trivialPlan = RunOptimizeTasks(
                memo,
                rootGroupId,
                rootSerialReq,
                EngineStages.TrivialPlan,
                new SearchSettings(ceOptions, trivialCtx),
                activeRegistry,
                new SearchSwitches(false, false, false, false, false, false, disableRowGoal, forceOrderGroup, forceHashGroup, noPerformanceSpool));
            if (trivialPlan is not null && trivialPlan.Node.Cost.SubtreeCost <= costContext.CostThresholdForParallelism)
            {
                return new OptimizationResult(trivialPlan.Node, OptimizationStage.TrivialPlan, false);
            }
        }

        DeliveredPlan? bestPlan = null;
        var completedStage = OptimizationStage.Search1Serial;
        var traceFlags = StatementHints.QueryTraceOnFlags(hintList);
        var control = new StageSearchControl(traceFlags);
        var commute = !forceOrder;

        var parallelAllowed = costContext.EffectiveDop > 1
            && Costing.EngineCostingPipeline.EvaluateParallelEligibility(rootOp, catalog ?? new Catalog.DatabaseCatalog(), costContext, effectiveHints) == Costing.EngineNonParallelReason.None;

        bool ParallelWorthwhile() => parallelAllowed
            && (preferParallel || (bestPlan is not null && bestPlan.Node.Cost.SubtreeCost > costContext.CostThresholdForParallelism));

        void Consider(DeliveredPlan? candidate, OptimizationStage stage)
        {
            if (candidate is not null && (bestPlan is null || Replaces(bestPlan, candidate, rootSerialReq)))
            {
                bestPlan = candidate;
                completedStage = stage;
            }
        }

        OptimizationResult Finish() => new(
            bestPlan?.Node,
            completedStage,
            bestPlan is null,
            bestPlan is null ? "No valid physical plan found." : null);

        if (StageSearchControl.IsSearch0Applicable(rootGroup.TableCount, traceFlags))
        {
            RunExploreTasks(memo, rootGroupId, EngineStages.Search0, new SearchSettings(ceOptions, costContext), activeRegistry, allowJoinCommute: false, allowBushy: false);
            Consider(
                RunOptimizeTasks(
                    memo,
                    rootGroupId,
                    rootSerialReq,
                    EngineStages.Search0,
                    new SearchSettings(ceOptions, costContext with { EffectiveDop = 1 }),
                    activeRegistry,
                    new SearchSwitches(false, false, false, forceHash, forceMerge, forceLoop, disableRowGoal, forceOrderGroup, forceHashGroup, noPerformanceSpool)),
                OptimizationStage.Search0);
            control.CompleteStage(bestPlan?.Node.Cost.SubtreeCost);
            if (control.StopSearch(EngineStages.Search0))
            {
                return Finish();
            }
        }

        if (StageSearchControl.IsSearch1Applicable(traceFlags))
        {
            RunExploreTasks(memo, rootGroupId, EngineStages.Search1, new SearchSettings(ceOptions, costContext), activeRegistry, allowJoinCommute: commute, allowBushy: false);

            Consider(
                RunOptimizeTasks(
                    memo,
                    rootGroupId,
                    rootSerialReq,
                    EngineStages.Search1,
                    new SearchSettings(ceOptions, costContext with { EffectiveDop = 1 }),
                    activeRegistry,
                    new SearchSwitches(commute, false, true, forceHash, forceMerge, forceLoop, disableRowGoal, forceOrderGroup, forceHashGroup, noPerformanceSpool)),
                OptimizationStage.Search1Serial);

            if (ParallelWorthwhile())
            {
                Consider(
                    RunOptimizeTasks(
                        memo,
                        rootGroupId,
                        rootSerialReq with { Parallel = true },
                        EngineStages.Search1,
                        new SearchSettings(ceOptions, costContext),
                        activeRegistry,
                        new SearchSwitches(commute, false, true, forceHash, forceMerge, forceLoop, disableRowGoal, forceOrderGroup, forceHashGroup, noPerformanceSpool)),
                    OptimizationStage.Search1Parallel);
            }

            control.CompleteStage(bestPlan?.Node.Cost.SubtreeCost);
            if (control.StopSearch(EngineStages.Search1))
            {
                return Finish();
            }
        }

        if (!StageSearchControl.IsSearch2Applicable(rootGroup.TableCount, traceFlags))
        {
            return Finish();
        }

        var search2Parallel = ParallelWorthwhile();
        RunExploreTasks(memo, rootGroupId, EngineStages.Search2, new SearchSettings(ceOptions, costContext), activeRegistry, allowJoinCommute: commute, allowBushy: commute);
        Consider(
            RunOptimizeTasks(
                memo,
                rootGroupId,
                search2Parallel ? rootSerialReq with { Parallel = true } : rootSerialReq,
                EngineStages.Search2,
                new SearchSettings(ceOptions, search2Parallel ? costContext : costContext with { EffectiveDop = 1 }),
                activeRegistry,
                new SearchSwitches(commute, commute, true, forceHash, forceMerge, forceLoop, disableRowGoal, forceOrderGroup, forceHashGroup, noPerformanceSpool)),
            OptimizationStage.Search2);

        return Finish();
    }

    private static void RunExploreTasks(
        EngineMemo memo,
        int rootGroupId,
        EngineStages stage,
        SearchSettings settings,
        EngineRuleRegistry registry,
        bool allowJoinCommute,
        bool allowBushy)
    {
        var (ceOptions, costContext) = settings;

        var stack = new Stack<IOptTask>();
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
                    if (!ee.InputsExplored)
                    {
                        stack.Push(ee with { InputsExplored = true });
                        foreach (var childId in ee.Expr.ChildGroupIds.Where(childId => !exploredGroups.Contains(childId)))
                        {
                            stack.Push(new ExploreGroupTask(childId, ee.Stage));
                        }

                        break;
                    }

                    var ruleCtx = new EngineRuleContext(
                        memo,
                        ee.GroupId,
                        ee.Stage,
                        new SearchSettings(ceOptions, costContext),
                        RequiredProperties.AnySerial,
                        new SearchSwitches(allowJoinCommute, allowBushy, true, false, false, false),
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
                            if (sub.LogicalExpr is { } newExpr && group.Expressions.Count < MaxExplorationExprsPerGroup && group.TryAddExpression(newExpr))
                            {
                                    foreach (var newChildId in newExpr.ChildGroupIds.Where(newChildId => !exploredGroups.Contains(newChildId)))
                                    {
                                        stack.Push(new ExploreGroupTask(newChildId, ee.Stage));
                                    }

                                    stack.Push(new ExploreExprTask(ee.GroupId, newExpr, ee.Stage));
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
        EngineStages stage,
        SearchSettings settings,
        EngineRuleRegistry registry,
        SearchSwitches switches)
    {
        var (ceOptions, costContext) = settings;
        var (allowJoinCommute, allowBushy, allowMergeJoin, forceHash, forceMerge, forceLoop, disableRowGoal, forceOrderGroup, forceHashGroup, noPerformanceSpool) = switches;

        var active = new HashSet<(int GroupId, RequiredProperties Required, EngineStages Stage)>();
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
                        new SearchSettings(ceOptions, costContext),
                        required,
                        new SearchSwitches(allowJoinCommute, allowBushy, allowMergeJoin, forceHash, forceMerge, forceLoop, disableRowGoal, forceOrderGroup, forceHashGroup, noPerformanceSpool),
                        (childId, childReq) => OptimizeGroup(
                            childId,
                            childReq,
                            Repeats(required) || Repeats(childReq) ? double.PositiveInfinity : bestCost));

                    foreach (var rule in registry.GetMatchingRules(expr, EngineRuleKind.Implementation, stage, ruleCtx))
                    {
                        foreach (var sub in rule.Apply(expr, ruleCtx))
                        {
                            if (sub.PhysicalPlan is not { } candidate)
                            {
                                continue;
                            }

                            if (!group.Properties.OuterRefs.IsEmpty)
                            {
                                candidate = candidate with { Node = Rules.JoinToNestedLoopsRule.UnderItsFilter(candidate.Node) };
                            }

                            if (Repeats(required))
                            {
                                candidate = candidate with
                                {
                                    Node = Rules.JoinToNestedLoopsRule.PreferCheaperHeapShape(
                                        candidate.Node, required.RowGoal, required.Context!.GoalRewinds, required.Context.GoalRebinds),
                                };
                            }

                            var enforced = EnginePropertyEnforcer.Enforce(
                                candidate, required, group.Properties.EquivalenceClasses, memo.ColRefs, costContext, group.Properties.OutputCols.Count, !group.Properties.OuterRefs.IsEmpty);
                            var sortChildContext = LoopJoinChildContext.Rebind(required.Context, !group.Properties.OuterRefs.IsEmpty);
                            if (enforced.Node.Kind == PhysicalOperatorKind.Sort
                                && ((required.RowGoal > 0.0 && candidate.Node.ActiveRowGoal > 0.0)
                                    || sortChildContext != required.Context))
                            {
                                var fullCandidate = OptimizeGroup(
                                    groupId,
                                    new RequiredProperties(EquatableList<ColRefSortKey>.Empty, required.Parallel, 0.0, Context: sortChildContext),
                                    bestCost);
                                if (fullCandidate is null)
                                {
                                    continue;
                                }

                                enforced = EnginePropertyEnforcer.Enforce(
                                    fullCandidate, required, group.Properties.EquivalenceClasses, memo.ColRefs, costContext, group.Properties.OutputCols.Count, !group.Properties.OuterRefs.IsEmpty);
                            }
                            var candidateCost = enforced.Node.Cost.SubtreeCost;
                            if (best is null ? candidateCost < bestCost || Repeats(required) : Replaces(best, enforced, required))
                            {
                                best = enforced;
                                bestCost = candidateCost;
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

    private static bool Repeats(RequiredProperties required) =>
        required.Context is { } context && context.GoalRewinds + context.GoalRebinds > 0.0;

    private static bool Replaces(DeliveredPlan incumbent, DeliveredPlan candidate, RequiredProperties required)
    {
        if (incumbent.Node is { IsBatchMode: false, Cost.Lines: { } held }
            && candidate.Node is { IsBatchMode: false, Cost.Lines: { } offered })
        {
            var rewinds = required.Context?.GoalRewinds ?? 0.0;
            var rebinds = required.Context?.GoalRebinds ?? 0.0;
            return BestPlanComparison.ReplacesIncumbent(
                held.TotalToGoal(required.RowGoal, rewinds, rebinds),
                offered.TotalToGoal(required.RowGoal, rewinds, rebinds));
        }

        return BestPlanComparison.ReplacesIncumbent(incumbent.Node.Cost.SubtreeCost, candidate.Node.Cost.SubtreeCost);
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
