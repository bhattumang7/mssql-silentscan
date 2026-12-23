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
        EngineRuleRegistry? registry = null,
        string? moduleName = null)
    {
        ArgumentNullException.ThrowIfNull(statement);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(ceOptions);
        ArgumentNullException.ThrowIfNull(costContext);

        var bound = SqlAlgebrizer.Bind(statement, catalog, moduleName);
        var matched = ComputedColumnMatching.Apply(bound, statement, catalog, moduleName);
        var normalized = QueryNormalizer.Normalize(matched, bound.ColRefs, catalog, hints: bound.QueryHints);
        return OptimizeRelOp(normalized, bound.ColRefs, ceOptions, costContext, registry, bound.QueryHints, catalog);
    }

    public static OptimizationResult OptimizeRelOp(
        RelOp rootOp,
        ColRefTable colRefs,
        CardinalityModelOptions ceOptions,
        CostModelContext costContext,
        EngineRuleRegistry? registry = null,
        IReadOnlyList<OptimizerHint>? hints = null,
        DatabaseCatalog? catalog = null,
        DmlTarget? target = null)
    {
        try
        {
            return OptimizeRelOpCore(rootOp, colRefs, ceOptions, costContext, registry, hints, catalog, target);
        }
        catch (Cardinality.UnmodeledEstimateException ex)
        {
            return new OptimizationResult(null, OptimizationStage.Unmodeled, true, ex.Message);
        }
        catch (InvalidOperationException ex) when (ex.InnerException is Cardinality.UnmodeledEstimateException declined)
        {
            return new OptimizationResult(null, OptimizationStage.Unmodeled, true, declined.Message);
        }
    }

    private static OptimizationResult OptimizeRelOpCore(
        RelOp rootOp,
        ColRefTable colRefs,
        CardinalityModelOptions ceOptions,
        CostModelContext costContext,
        EngineRuleRegistry? registry,
        IReadOnlyList<OptimizerHint>? hints,
        DatabaseCatalog? catalog,
        DmlTarget? target)
    {
        ArgumentNullException.ThrowIfNull(rootOp);
        ArgumentNullException.ThrowIfNull(colRefs);
        ArgumentNullException.ThrowIfNull(ceOptions);
        ArgumentNullException.ThrowIfNull(costContext);

        if (colRefs.HintError is { } raised)
        {
            return new OptimizationResult(null, OptimizationStage.Unmodeled, true, string.Create(CultureInfo.InvariantCulture, $"Msg {raised}")) { ErrorNumber = raised };
        }

        var trivialPlanDisabled = catalog?.EnabledGlobalTraceFlags?.Contains(8757) == true
            || StatementHints.QueryTraceOnFlags([.. hints ?? []]).Contains(8757);
        rootOp = ComparisonConstantConversion.Apply(rootOp, colRefs, trivialPlanDisabled);
        if (FindUnmodeledReason(rootOp) is { } unmodeledReason)
        {
            return new OptimizationResult(null, OptimizationStage.Unmodeled, true, unmodeledReason);
        }

        var activeRegistry = registry ?? EngineRuleRegistry.CreateDefault();
        var localJoinHints = LocalJoinHints(rootOp).ToList();
        var memo = new EngineMemo(colRefs, catalog) { ExpandNAryJoins = catalog?.EnabledGlobalTraceFlags?.Contains(9111) != true && !StatementHints.QueryTraceOnFlags([.. hints ?? []]).Contains(9111) };
        memo.RowLimit = new WorktableRowLimit(HasJoinHint(hints ?? [], OptimizerHintKind.RobustPlan));
        var rootGroupId = memo.InsertRelOp(rootOp, ceOptions);
        var rootGroup = memo.GetGroup(rootGroupId);

        var effectiveHints = hints ?? [];
        var hintList = effectiveHints as IList<OptimizerHint> ?? [.. effectiveHints];
        if (StatementHints.UsesHint(hintList, "DISALLOW_BATCH_MODE"))
        {
            costContext = costContext with { BatchModeEnabled = false, ColumnstoreBatchModeEnabled = false };
        }

        memo.UnionForms = Rules.UnionArms.FromHints(effectiveHints);
        var forceHash = HasJoinHint(effectiveHints, OptimizerHintKind.HashJoin);
        var forceMerge = HasJoinHint(effectiveHints, OptimizerHintKind.MergeJoin);
        var forceLoop = HasJoinHint(effectiveHints, OptimizerHintKind.LoopJoin);
        var forceOrder = localJoinHints.Count > 0 || HasJoinHint(effectiveHints, OptimizerHintKind.ForceOrder);
        if (ConflictingJoinHint(localJoinHints, forceHash, forceMerge, forceLoop) is { } conflict)
        {
            return new OptimizationResult(null, OptimizationStage.Unmodeled, true, conflict);
        }

        if (!memo.ExpandNAryJoins && !forceOrder && NAryJoinStarExpansion.HasNAryCluster(rootOp))
        {
            return new OptimizationResult(null, OptimizationStage.Unmodeled, true, "No valid physical plan found.")
            {
                ErrorNumber = IndexHintResolution.HintsBlockPlan,
            };
        }

        var forceOrderGroup = HasJoinHint(effectiveHints, OptimizerHintKind.OrderGroup);
        var forceHashGroup = HasJoinHint(effectiveHints, OptimizerHintKind.HashGroup);
        var noPerformanceSpool = HasJoinHint(effectiveHints, OptimizerHintKind.NoPerformanceSpool);
        var disableRowGoal = StatementHints.UsesHint(hintList, "DISABLE_OPTIMIZER_ROWGOAL")
            || StatementHints.QueryTraceOnFlags(hintList).Contains(4138);
        var preferParallel = StatementHints.UsesHint(hintList, "ENABLE_PARALLEL_PLAN_PREFERENCE")
            || StatementHints.QueryTraceOnFlags(hintList).Contains(8649);
        var rootRowGoal = disableRowGoal ? 0.0 : ExtractFastRowGoal(effectiveHints);

        var halloween = HalloweenRequirement.ForRoot(
            rootOp,
            target,
            catalog?.IdentifierComparer ?? StringComparer.OrdinalIgnoreCase,
            catalog?.EnabledGlobalTraceFlags?.Contains(8692) == true || StatementHints.QueryTraceOnFlags(hintList).Contains(8692));
        var rootSerialReq = new RequiredProperties(EquatableList<ColRefSortKey>.Empty, Parallel: false, RowGoal: rootRowGoal) { Halloween = halloween.Requirement };

        var parallelAllowed = costContext.EffectiveDop > 1
            && Costing.EngineCostingPipeline.EvaluateParallelEligibility(rootOp, catalog ?? new Catalog.DatabaseCatalog(), costContext, effectiveHints) == Costing.EngineNonParallelReason.None;
        var parallelForced = parallelAllowed && preferParallel;

        if (!parallelForced && !forceHash && !forceMerge && !forceLoop && rootGroup.TableCount < 2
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
                return halloween.Annotate(
                    new OptimizationResult(trivialPlan.Node.AsShown().WithBatchToRowCost(costContext.EffectiveDop), OptimizationStage.TrivialPlan, false),
                    trivialPlan.Node);
            }
        }

        DeliveredPlan? bestPlan = null;
        var completedStage = OptimizationStage.Search1Serial;
        var traceFlags = StatementHints.QueryTraceOnFlags(hintList);
        var control = new StageSearchControl(traceFlags);
        var commute = !forceOrder;

        var bestIsParallel = false;
        var rootOrderColumns = OrderColumns(rootOp);

        bool ParallelWorthwhile() => parallelAllowed
            && (preferParallel || (bestPlan is not null && bestPlan.Node.Cost.SubtreeCost > costContext.CostThresholdForParallelism));

        void Consider(DeliveredPlan? candidate, OptimizationStage stage, bool parallel)
        {
            if (candidate is null)
            {
                return;
            }

            var preferred = parallelForced && parallel != bestIsParallel
                ? parallel
                : bestPlan is null || Replaces(bestPlan.Node, candidate.Node, rootSerialReq);
            if (bestPlan is null || preferred)
            {
                bestPlan = candidate;
                bestIsParallel = parallel;
                completedStage = stage;
            }
        }

        bool TraceFlagOn(int flag) => traceFlags.Contains(flag) || catalog?.EnabledGlobalTraceFlags?.Contains(flag) == true;

        var joinHintNamed = forceLoop || forceMerge || forceHash;
        memo.JoinRulesOff = ((joinHintNamed && !forceLoop) || TraceFlagOn(9165) ? JoinRuleGroups.Loop : JoinRuleGroups.None)
            | ((joinHintNamed && !forceMerge) || TraceFlagOn(8743) ? JoinRuleGroups.Merge : JoinRuleGroups.None)
            | ((joinHintNamed && !forceHash) || TraceFlagOn(9164) ? JoinRuleGroups.Hash : JoinRuleGroups.None);

        SearchSwitches WithJoinSides(SearchSwitches switches) => switches with
        {
            DisableLeftJoins = TraceFlagOn(8742),
            DisableRightJoins = TraceFlagOn(8741),
        };

        DeliveredPlan? SerialSearch(EngineStages stage, SearchSwitches switches) => RunOptimizeTasks(
            memo,
            rootGroupId,
            rootSerialReq,
            stage,
            new SearchSettings(ceOptions, costContext with { EffectiveDop = 1 }),
            activeRegistry,
            WithJoinSides(switches));

        var starPending = !forceOrder && !forceLoop && !forceMerge;

        void ExpandStarJoins(EngineStages stage, SearchSwitches switches)
        {
            if (!starPending || stage == EngineStages.Search0)
            {
                return;
            }

            starPending = false;
            var starFlags = StarTraceFlags.From(traceFlags, catalog?.EnabledGlobalTraceFlags);
            if (NAryJoinStarExpansion.Expand(memo, rootOp, ceOptions, starFlags))
            {
                RunExploreTasks(memo, rootGroupId, stage, new SearchSettings(ceOptions, costContext), activeRegistry, switches.AllowJoinCommute, switches.AllowBushy);
            }
        }

        DeliveredPlan? ParallelSearch(EngineStages stage, SearchSwitches switches)
        {
            ExpandStarJoins(stage, switches);
            var parallelPlan = RunOptimizeTasks(
                memo,
                rootGroupId,
                rootSerialReq with { Parallel = true },
                stage,
                new SearchSettings(ceOptions, costContext),
                activeRegistry,
                WithJoinSides(switches));
            if (parallelPlan is not { IsParallel: true } || parallelPlan.Node is { Kind: PhysicalOperatorKind.ParallelExchange, Children: [{ IsParallel: false }] })
            {
                return null;
            }

            var gathered = EnginePropertyEnforcer.Gather(
                parallelPlan,
                rootOrderColumns,
                rootRowGoal,
                costContext,
                parallelPlan.Node.Metadata?.StateColumns ?? rootGroup.Properties.OutputCols.Count,
                parallelPlan.Node.Metadata?.StateColumns is null ? OutputRowBytes(rootGroup.Properties.OutputCols, colRefs) : null);
            return halloween.Requirement is not { } wanted || wanted.Satisfies(gathered.Node) ? gathered : null;
        }

        void Search(EngineStages stage, OptimizationStage serialStage, OptimizationStage parallelStage, SearchSwitches switches, bool parallelByCost)
        {
            if (!parallelForced)
            {
                Consider(SerialSearch(stage, switches), serialStage, parallel: false);
            }

            if (parallelForced || (parallelByCost && ParallelWorthwhile()))
            {
                Consider(ParallelSearch(stage, switches), parallelStage, parallel: true);
            }

            if (parallelForced && bestPlan is null)
            {
                Consider(SerialSearch(stage, switches), serialStage, parallel: false);
            }
        }

        OptimizationResult Finish() => halloween.Annotate(
            new OptimizationResult(
                bestPlan?.Node.AsShown().WithBatchToRowCost(costContext.EffectiveDop),
                completedStage,
                bestPlan is null,
                bestPlan is null ? "No valid physical plan found." : null)
            {
                ErrorNumber = bestPlan is not null || colRefs.SearchDeclined
                    ? null
                    : memo.RowLimit.ErrorNumber
                        ?? (memo.UnionFormForced
                            || colRefs.HintsForceSearch && SearchIsComplete(rootOp, HintedTables(rootOp))
                            || (forceHash || forceMerge) && !forceLoop && HasKeylessInnerJoin(rootOp)
                                ? IndexHintResolution.HintsBlockPlan
                                : null),
            },
            bestPlan?.Node);

        if (StageSearchControl.IsSearch0Applicable(rootGroup.TableCount, traceFlags))
        {
            RunExploreTasks(memo, rootGroupId, EngineStages.Search0, new SearchSettings(ceOptions, costContext), activeRegistry, allowJoinCommute: false, allowBushy: false);
            Search(
                EngineStages.Search0,
                OptimizationStage.Search0,
                OptimizationStage.Search0,
                new SearchSwitches(false, false, false, forceHash, forceMerge, forceLoop, disableRowGoal, forceOrderGroup, forceHashGroup, noPerformanceSpool),
                parallelByCost: false);
            control.CompleteStage(bestPlan?.Node.Cost.SubtreeCost);
            if (control.StopSearch(EngineStages.Search0))
            {
                return Finish();
            }
        }

        if (StageSearchControl.IsSearch1Applicable(traceFlags))
        {
            RunExploreTasks(memo, rootGroupId, EngineStages.Search1, new SearchSettings(ceOptions, costContext), activeRegistry, allowJoinCommute: commute, allowBushy: false);

            Search(
                EngineStages.Search1,
                OptimizationStage.Search1Serial,
                OptimizationStage.Search1Parallel,
                new SearchSwitches(commute, false, true, forceHash, forceMerge, forceLoop, disableRowGoal, forceOrderGroup, forceHashGroup, noPerformanceSpool),
                parallelByCost: true);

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

        RunExploreTasks(memo, rootGroupId, EngineStages.Search2, new SearchSettings(ceOptions, costContext), activeRegistry, allowJoinCommute: commute, allowBushy: commute);
        Search(
            EngineStages.Search2,
            OptimizationStage.Search2,
            OptimizationStage.Search2,
            new SearchSwitches(commute, commute, true, forceHash, forceMerge, forceLoop, disableRowGoal, forceOrderGroup, forceHashGroup, noPerformanceSpool),
            parallelByCost: true);

        return Finish();
    }

    internal static int? OutputRowBytes(ColRefSet outputColumns, ColRefTable colRefs)
    {
        var columns = outputColumns.ToList().Select(colRefs.RowColumn).ToList();
        return columns.Count == 0 || columns.Exists(column => column.Type is null) ? null : Optimizer.Costing.OperatorCostModel.RowBytes(columns);
    }

    private static int OrderColumns(RelOp op) => op switch
    {
        RelSort sort => sort.OrderBy.Count,
        RelProject project => OrderColumns(project.Child),
        RelTop top => OrderColumns(top.Child),
        _ => 0,
    };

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
        var cutShort = 0;

        DeliveredPlan? OptimizeGroup(int groupId, RequiredProperties required, double upperBound)
        {
            if (taskBudget++ >= MaxOptimizationTasks)
            {
                cutShort++;
                return null;
            }

            var group = memo.GetGroup(groupId);
            var winnerKey = (required, stage);
            if (group.Winners.TryGetValue(winnerKey, out var cached) && cached.IsComplete
                && (cached.Plan is not null || upperBound <= cached.CostBound))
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
                cutShort++;
                return null;
            }

            var cutShortBefore = cutShort;

            DeliveredPlan? best = null;
            var bestCost = upperBound;

            try
            {
                var passes = required.Halloween is null ? 1 : 2;
                for (var pass = 0; pass < passes; pass++)
                {
                    var passDown = pass == 1;
                    var ruleCtx = new EngineRuleContext(
                        memo,
                        groupId,
                        stage,
                        new SearchSettings(ceOptions, costContext),
                        required,
                        new SearchSwitches(allowJoinCommute, allowBushy, allowMergeJoin, forceHash, forceMerge, forceLoop, disableRowGoal, forceOrderGroup, forceHashGroup, noPerformanceSpool)
                        {
                            DisableLeftJoins = switches.DisableLeftJoins,
                            DisableRightJoins = switches.DisableRightJoins,
                        },
                        (childId, childReq) => OptimizeGroup(
                            childId,
                            passDown ? childReq : childReq with { Halloween = null },
                            Repeats(required) || Repeats(childReq) ? double.PositiveInfinity : bestCost));

                    foreach (var (expr, rule) in registry.GetImplementationMoves(group.Expressions.ToList(), stage, ruleCtx))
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

                            candidate = candidate with
                            {
                                Node = (candidate.Node with { DeliveredColumns = candidate.Node.DeliveredColumns ?? group.Properties.OutputCols.Count })
                                    .WithLeafColumns(group.Properties.OutputCols.Count),
                            };

                            if (!required.Bitmaps.Equals(BitmapContext.Empty))
                            {
                                candidate = candidate with { Node = UnderBitmaps(candidate.Node, expr.Op, group, required, costContext.EffectiveDop) };
                            }

                            var enforcedInput = candidate.Node;
                            var enforced = EnginePropertyEnforcer.Enforce(
                                candidate, required, group.Properties.EquivalenceClasses, memo.ColRefs, costContext, group.Properties.OutputCols.Count, !group.Properties.OuterRefs.IsEmpty, group.Properties.MaxCardinality);
                            var sortChildContext = LoopJoinChildContext.Rebind(required.Context, !group.Properties.OuterRefs.IsEmpty);
                            if (enforced.Node.Kind == PhysicalOperatorKind.Sort
                                && ((required.RowGoal > 0.0 && candidate.Node.ActiveRowGoal > 0.0)
                                    || sortChildContext != required.Context))
                            {
                                var fullCandidate = OptimizeGroup(
                                    groupId,
                                    new RequiredProperties(EquatableList<ColRefSortKey>.Empty, required.Parallel, 0.0, Context: sortChildContext) { Bitmaps = required.Bitmaps },
                                    bestCost);
                                if (fullCandidate is null)
                                {
                                    continue;
                                }

                                enforcedInput = fullCandidate.Node;
                                enforced = EnginePropertyEnforcer.Enforce(
                                    fullCandidate, required, group.Properties.EquivalenceClasses, memo.ColRefs, costContext, group.Properties.OutputCols.Count, !group.Properties.OuterRefs.IsEmpty, group.Properties.MaxCardinality);
                            }
                            if (memo.RowLimit.Refuses(enforced.Node, candidate.Node, enforcedInput, expr, groupId, memo, required.RequiredOrder))
                            {
                                continue;
                            }

                            var candidateCost = CostToGoal(enforced.Node, required);
                            if (best is null ? candidateCost <= bestCost || Repeats(required) : Replaces(best.Node, enforced.Node, required))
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
            else if (cutShort == cutShortBefore)
            {
                group.Winners[winnerKey] = new EngineWinner(null, upperBound, IsComplete: true);
            }

            return best;
        }

        return OptimizeGroup(rootGroupId, rootRequired, double.PositiveInfinity);
    }

    private static PhysicalPlanNode UnderBitmaps(PhysicalPlanNode node, RelOp op, EngineGroup group, RequiredProperties required, int dop)
    {
        var bitmaps = required.Bitmaps;
        var reduced = node with { EstimatedRows = bitmaps.Reduce(group.EstimatedRows) };
        if (op is RelGet && required.PreferBatchMode && IsRowstoreScan(node, group) && bitmaps.Total < 0)
        {
            var saved = group.BaseRows * CostConstants.BatchScanUnderBitmapCpuSavingPerRow / (node.IsParallel ? Math.Max(1, dop) : 1);
            reduced = reduced with { Cost = reduced.Cost with { CpuCost = reduced.Cost.CpuCost - saved, SubtreeCost = reduced.Cost.SubtreeCost - saved } };
        }

        if (op is not RelGet { OutputCols.Count: > 0 } get || !bitmaps.ProbeFilterTables.Contains(get.OutputCols[0]))
        {
            return reduced;
        }

        return new PhysicalPlanNode(
            PhysicalOperatorKind.Filter,
            "Filter (Bitmap Probe)",
            reduced.EstimatedRows,
            reduced.AverageRowBytes,
            reduced.Cost with { IoCost = 0.0, CpuCost = 0.0, SubtreeIoCost = reduced.Cost.EffectiveSubtreeIoCost },
            [reduced])
        {
            IsParallel = reduced.IsParallel,
            IsBatchMode = reduced.IsBatchMode,
            DeliveredColumns = reduced.DeliveredColumns,
            DeliveredOrder = reduced.DeliveredOrder,
            ActiveRowGoal = reduced.ActiveRowGoal,
        };
    }

    private static bool IsRowstoreScan(PhysicalPlanNode node, EngineGroup group) =>
        node is { Children.Count: 0, Kind: PhysicalOperatorKind.TableScan or PhysicalOperatorKind.ClusteredIndexScan or PhysicalOperatorKind.IndexScan }
        && !Rules.EngineAccessHelper.HasColumnstoreAccess(group);

    private static bool Repeats(RequiredProperties required) =>
        required.Context is { } context && context.GoalRewinds + context.GoalRebinds > 0.0;

    private static double CostToGoal(PhysicalPlanNode node, RequiredProperties required) =>
        node is { IsBatchMode: false, Cost.Lines: { } lines }
            ? lines.TotalToGoal(required.RowGoal, required.Context?.GoalRewinds ?? 0.0, required.Context?.GoalRebinds ?? 0.0)
            : node.Cost.SubtreeCost;

    internal static bool Replaces(PhysicalPlanNode incumbent, PhysicalPlanNode candidate, RequiredProperties required) =>
        !Repeats(required) || (HasCostLines(incumbent) && HasCostLines(candidate))
            ? BestPlanComparison.ReplacesIncumbent(CostToGoal(incumbent, required), CostToGoal(candidate, required))
            : BestPlanComparison.ReplacesIncumbent(incumbent.Cost.SubtreeCost, candidate.Cost.SubtreeCost);

    private static bool HasCostLines(PhysicalPlanNode node) => node is { IsBatchMode: false, Cost.Lines: not null };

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

    private static bool SearchIsComplete(RelOp op, List<ColRefSet> hinted) => op switch
    {
        RelGet => true,
        RelSelect s => SearchIsComplete(s.Child, hinted),
        RelProject p => SearchIsComplete(p.Child, hinted),
        RelSort so => SearchIsComplete(so.Child, hinted),
        RelTop t => SearchIsComplete(t.Child, hinted),
        RelGroupBy g => SearchIsComplete(g.Child, hinted),
        RelSequenceProject sq => SearchIsComplete(sq.Child, hinted),
        RelSpool sp => SearchIsComplete(sp.Child, hinted),
        RelUnionAll ua => SearchIsComplete(ua.Left, hinted) && SearchIsComplete(ua.Right, hinted),
        RelJoin { IsApply: false } j => !HasSeekableResidual(j.ResidualPredicate, hinted) && j.Kind switch
        {
            JoinKind.Inner => SearchIsComplete(j.Left, hinted) && SearchIsComplete(j.Right, hinted),
            JoinKind.LeftOuter or JoinKind.LeftAntiSemi => IsTableAccess(j.Right) && SearchIsComplete(j.Left, hinted),
            JoinKind.LeftSemi => IsTableAccess(j.Right) && HintedTables(j.Left).Count == 0 && SearchIsComplete(j.Left, hinted),
            _ => false,
        },
        _ => false,
    };

    private static bool IsTableAccess(RelOp op) => op is RelGet or RelSelect { Child: RelGet };

    private static List<ColRefSet> HintedTables(RelOp op) => op switch
    {
        RelGet { TableHints: { } hints } get when hints.ForceSeek || hints.ForcedIndexes is { Count: > 0 } => [ColRefSet.From(get.OutputCols)],
        RelSelect s => HintedTables(s.Child),
        RelProject p => HintedTables(p.Child),
        RelSort so => HintedTables(so.Child),
        RelTop t => HintedTables(t.Child),
        RelGroupBy g => HintedTables(g.Child),
        RelSequenceProject sq => HintedTables(sq.Child),
        RelSpool sp => HintedTables(sp.Child),
        RelUnionAll ua => [.. HintedTables(ua.Left), .. HintedTables(ua.Right)],
        RelJoin j => [.. HintedTables(j.Left), .. HintedTables(j.Right)],
        _ => [],
    };

    private static bool HasSeekableResidual(ScalarOp? residual, List<ColRefSet> hinted) =>
        residual is not null && hinted.Exists(table => IsSeekableAgainst(residual, table));

    private static bool IsSeekableAgainst(ScalarOp op, ColRefSet table) => op switch
    {
        ScaLogical { Operator: LogicalBoolOp.And } and => and.Children.Any(child => IsSeekableAgainst(child, table)),
        ScaLogical { Operator: LogicalBoolOp.Or } or => or.Children.All(child => IsSeekableAgainst(child, table)),
        ScaComp { Operator: not ComparisonOperator.NotEqual } comparison =>
            BindsFromOutside(comparison.Left, comparison.Right, table) || BindsFromOutside(comparison.Right, comparison.Left, table),
        ScaBetween { IsNot: false } between =>
            BindsFromOutside(between.Column, between.Low, table) || BindsFromOutside(between.Column, between.High, table),
        ScaInList { IsNot: false } list => list.Values.Any(value => BindsFromOutside(list.Column, value, table)),
        _ => false,
    };

    private static bool BindsFromOutside(ScalarOp column, ScalarOp value, ColRefSet table)
    {
        while (column is ScaConvert convert)
        {
            column = convert.Child;
        }

        if (column is not ScaColRef reference || !table.Contains(reference.ColRef))
        {
            return false;
        }

        var used = value.UsedColRefs();
        return !used.IsEmpty && used.Intersect(table).IsEmpty;
    }

    private static bool HasKeylessInnerJoin(RelOp op) => op switch
    {
        RelSelect s => HasKeylessInnerJoin(s.Child),
        RelProject p => HasKeylessInnerJoin(p.Child),
        RelSort so => HasKeylessInnerJoin(so.Child),
        RelTop t => HasKeylessInnerJoin(t.Child),
        RelGroupBy g => HasKeylessInnerJoin(g.Child),
        RelJoin { Kind: JoinKind.Inner, IsApply: false, ResidualPredicate: null } j
            when IsTableAccess(j.Left) && IsTableAccess(j.Right) && j.Predicates.All(static p => p.Operator != ComparisonOperator.Equal) => true,
        RelJoin j => HasKeylessInnerJoin(j.Left) || HasKeylessInnerJoin(j.Right),
        _ => false,
    };

    private static IEnumerable<JoinHint> LocalJoinHints(RelOp op) => op switch
    {
        RelJoin j => LocalJoinHints(j.Left).Concat(LocalJoinHints(j.Right)).Concat(new[] { j.Hint, j.ReplacedHint }.Where(hint => hint != JoinHint.None)),
        RelSelect s => LocalJoinHints(s.Child),
        RelProject p => LocalJoinHints(p.Child),
        RelSort so => LocalJoinHints(so.Child),
        RelTop t => LocalJoinHints(t.Child),
        RelGroupBy g => LocalJoinHints(g.Child),
        RelSequenceProject sq => LocalJoinHints(sq.Child),
        RelSpool sp => LocalJoinHints(sp.Child),
        RelUnionAll ua => LocalJoinHints(ua.Left).Concat(LocalJoinHints(ua.Right)),
        _ => [],
    };

    private static string? ConflictingJoinHint(List<JoinHint> localHints, bool hash, bool merge, bool loop)
    {
        if (!hash && !merge && !loop)
        {
            return null;
        }

        foreach (var hint in localHints)
        {
            if (hint == JoinHint.Remote)
            {
                return "Msg 1071: Cannot specify a JOIN algorithm with a remote JOIN.";
            }

            if (!(hint switch { JoinHint.Hash => hash, JoinHint.Merge => merge, JoinHint.Loop => loop, _ => true }))
            {
                return "Msg 1042: Conflicting JOIN optimizer hints specified.";
            }
        }

        return null;
    }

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
