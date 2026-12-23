using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Optimizer.Engine.Rules;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;

namespace SilentScan.Core.Optimizer.Migration;

public enum PlanMigrationVerdict
{
    Unmodeled,
    Unchanged,
    Safe,
    Improved,
    Regression,
    DataDependent,
}

public sealed record EmpiricalCardinalityContext(
    IReadOnlyDictionary<string, double>? TableRowOverrides = null,
    IReadOnlyDictionary<string, double>? FilterSelectivityOverrides = null,
    IReadOnlyDictionary<string, double>? JoinRowOverrides = null,
    IReadOnlyDictionary<string, double>? AscendingKeyRowOverrides = null)
{
    public static readonly EmpiricalCardinalityContext Empty = new();

    public static string FilterKey(string tableQualifiedName, IReadOnlyList<string> columns)
    {
        var sorted = columns.OrderBy(c => c, StringComparer.OrdinalIgnoreCase);
        return $"{tableQualifiedName}|{string.Join(",", sorted)}";
    }

    public static string JoinKey(string leftTable, string leftCol, string rightTable, string rightCol)
    {
        var left = $"{leftTable}.{leftCol}";
        var right = $"{rightTable}.{rightCol}";
        return StringComparer.OrdinalIgnoreCase.Compare(left, right) <= 0
            ? $"{left}={right}"
            : $"{right}={left}";
    }

    public static string AscendingKey(string tableQualifiedName, string columnName) =>
        $"{tableQualifiedName}|{columnName}";
}

public sealed record PlanMigrationAssessment(
    string SourcePath,
    int Line,
    int Column,
    PlanMigrationVerdict Verdict,
    string OldPlanSignature,
    string NewPlanSignature,
    double OldTrueCost,
    double NewTrueCost,
    double ScaleFactor,
    string? RecommendedFixHint,
    double? FixedTrueCost,
    string Summary);

public sealed record PlanRegressionRequest(
    string SourcePath,
    CardinalityModelOptions CurrentOptions,
    CardinalityModelOptions TargetOptions,
    EmpiricalCardinalityContext? Empirical = null,
    double ScaleFactor = 1.0);

public sealed record UnmodeledReasonCount(string Reason, int Count);

public sealed record PlanMigrationCoverageSummary(
    int TotalStatements,
    int ModeledStatements,
    int UnmodeledStatements,
    IReadOnlyList<UnmodeledReasonCount> UnmodeledReasons);

public sealed record PlanMigrationBatchResult(
    IReadOnlyList<PlanMigrationAssessment> Assessments,
    PlanMigrationCoverageSummary Coverage);

public static class PlanRegressionAnalyzer
{
    private const double RegressionRatioThreshold = 1.25;

    private const double RegressionAbsoluteCostFloor = 0.01;

    private static readonly int[] SupportedCompatLevels = [100, 110, 120, 130, 140, 150, 160, 170];

    internal static readonly (string HintName, Func<CardinalityModelOptions, CardinalityModelOptions> Apply)[] CandidateFixHints =
    [
        ("ASSUME_FULL_INDEPENDENCE_FOR_FILTER_ESTIMATES", o => o with { FilterStrategy = FilterCombinationStrategy.Independence }),
        ("ASSUME_MIN_SELECTIVITY_FOR_FILTER_ESTIMATES", o => o with { FilterStrategy = FilterCombinationStrategy.MinSelectivity }),
        ("ASSUME_PARTIAL_CORRELATION_FOR_FILTER_ESTIMATES", o => o with { FilterStrategy = FilterCombinationStrategy.ExponentialBackoff }),
        ("ASSUME_JOIN_PREDICATE_DEPENDS_ON_FILTERS", o => o with { AssumeJoinPredicateDependsOnFilters = true }),
        ("DISABLE_DEFERRED_COMPILATION_TV", o => o with { DeferredTableVariableCompilation = false }),
        ("ENABLE_QUERY_OPTIMIZER_HOTFIXES", o => o with { QueryOptimizerHotfixesEnabled = true }),
        ("FORCE_LEGACY_CARDINALITY_ESTIMATION", o => o with
        {
            Estimator = CardinalityEstimator.Legacy,
            FilterStrategy = FilterCombinationStrategy.Independence,
            AssumeJoinPredicateDependsOnFilters = true,
            UseFineHistogramJoinAlignment = true,
        }),
    ];

    public static PhysicalPlanNode RecostPlan(
        PhysicalPlanNode plan,
        EmpiricalCardinalityContext empirical,
        CostModelContext ctx)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(empirical);
        ArgumentNullException.ThrowIfNull(ctx);

        var empiricalPass = RecostPlanWithRowGoal(plan, empirical, ctx, 0.0, empiricalRowsMap: null);
        var empiricalRowsMap = new Dictionary<PhysicalPlanNode, double>(ReferenceEqualityComparer.Instance);
        PopulateEmpiricalRowsMap(plan, empiricalPass, empiricalRowsMap);
        return RecostPlanWithRowGoal(plan, empirical, ctx, plan.ActiveRowGoal, empiricalRowsMap);
    }

    private static void PopulateEmpiricalRowsMap(
        PhysicalPlanNode original,
        PhysicalPlanNode recosted,
        Dictionary<PhysicalPlanNode, double> map)
    {
        map[original] = recosted.EstimatedRows;
        var count = Math.Min(original.Children.Count, recosted.Children.Count);
        for (var i = 0; i < count; i++)
        {
            PopulateEmpiricalRowsMap(original.Children[i], recosted.Children[i], map);
        }
    }

    private static PhysicalPlanNode RecostPlanWithRowGoal(
        PhysicalPlanNode plan,
        EmpiricalCardinalityContext empirical,
        CostModelContext ctx,
        double activeRowGoal,
        Dictionary<PhysicalPlanNode, double>? empiricalRowsMap)
    {
        var effectiveGoal = activeRowGoal > 0.0 ? activeRowGoal : plan.ActiveRowGoal;
        var recostedChildren = new List<PhysicalPlanNode>(plan.Children.Count);
        for (var i = 0; i < plan.Children.Count; i++)
        {
            var child = plan.Children[i];
            var childGoal = ComputeRecostChildRowGoal(plan, i, effectiveGoal, empiricalRowsMap);
            recostedChildren.Add(RecostPlanWithRowGoal(child, empirical, ctx, childGoal, empiricalRowsMap));
        }

        var compiled = RecostNode(plan, [.. plan.Children], EmpiricalCardinalityContext.Empty, ctx, effectiveGoal);
        var measured = RecostNode(plan, recostedChildren, empirical, ctx, effectiveGoal);
        var empRows = measured.Rows.Equals(compiled.Rows) ? plan.EstimatedRows : measured.Rows;
        var newCost = ShiftCost(plan.Cost, compiled.Cost, measured.Cost);

        return plan with
        {
            EstimatedRows = empRows,
            Cost = newCost,
            Children = recostedChildren,
        };
    }

    private static OperatorCost ShiftCost(OperatorCost compiled, OperatorCost atCompiledRows, OperatorCost atMeasuredRows)
    {
        if (compiled == OperatorCost.Zero)
        {
            return atMeasuredRows;
        }

        var io = atMeasuredRows.IoCost - atCompiledRows.IoCost;
        var cpu = atMeasuredRows.CpuCost - atCompiledRows.CpuCost;
        var subtree = atMeasuredRows.SubtreeCost - atCompiledRows.SubtreeCost;
        var grant = atMeasuredRows.MemoryGrantKb - atCompiledRows.MemoryGrantKb;
        var spill = atMeasuredRows.SpillIoCost - atCompiledRows.SpillIoCost;
        var subtreeIo = atMeasuredRows.EffectiveSubtreeIoCost - atCompiledRows.EffectiveSubtreeIoCost;
        if (io == 0.0 && cpu == 0.0 && subtree == 0.0 && grant == 0.0 && spill == 0.0 && subtreeIo == 0.0)
        {
            return compiled;
        }

        return compiled with
        {
            IoCost = compiled.IoCost + io,
            CpuCost = compiled.CpuCost + cpu,
            SubtreeCost = compiled.SubtreeCost + subtree,
            MemoryGrantKb = compiled.MemoryGrantKb + grant,
            SpillIoCost = compiled.SpillIoCost + spill,
            SubtreeIoCost = compiled.EffectiveSubtreeIoCost + subtreeIo,
            Lines = null,
        };
    }

    private static double ComputeRecostChildRowGoal(
        PhysicalPlanNode plan,
        int childIndex,
        double activeRowGoal,
        Dictionary<PhysicalPlanNode, double>? empiricalRowsMap)
    {
        if (plan.Kind == PhysicalOperatorKind.Top)
        {
            if (plan.Details.IsPercentTop)
            {
                return 0.0;
            }

            var variableGoal = plan.Details.IsVariableTop && plan.EstimatedRows > 0.0 ? plan.EstimatedRows + (plan.Details.Offset ?? 0L) : 0.0;
            var topGoal = plan.Details.TopN is > 0
                ? plan.Details.TopN.Value + (plan.Details.Offset ?? 0L)
                : variableGoal;
            if (activeRowGoal > 0.0 && topGoal > 0.0)
            {
                return Math.Min(activeRowGoal, topGoal);
            }

            return topGoal > 0.0 ? topGoal : activeRowGoal;
        }

        if (activeRowGoal <= 0.0)
        {
            return 0.0;
        }

        var child = plan.Children[childIndex];
        var childRows = empiricalRowsMap is not null && empiricalRowsMap.TryGetValue(child, out var empChild)
            ? empChild
            : child.EstimatedRows;
        var parentRows = empiricalRowsMap is not null && empiricalRowsMap.TryGetValue(plan, out var empParent)
            ? empParent
            : plan.EstimatedRows;
        return plan.Kind switch
        {
            PhysicalOperatorKind.Sort or PhysicalOperatorKind.HashAggregate or PhysicalOperatorKind.TableSpool => 0.0,
            PhysicalOperatorKind.HashJoin => childIndex == 0
                ? 0.0
                : EngineAccessHelper.ResolveHashJoinProbeRowGoal(
                    plan.Details.JoinKind ?? JoinKind.Inner,
                    childRows,
                    parentRows,
                    activeRowGoal,
                    plan.Details.JoinWithoutResidual,
                    plan.Details.OutputBitmapExponent),
            PhysicalOperatorKind.NestedLoopsJoin => childIndex == 0
                ? PhysicalProperties.CalculateChildRowGoal(childRows, parentRows, activeRowGoal)
                : 0.0,
            PhysicalOperatorKind.MergeJoin or PhysicalOperatorKind.StreamAggregate or PhysicalOperatorKind.Filter or PhysicalOperatorKind.WindowAggregate or PhysicalOperatorKind.ParallelExchange
                => PhysicalProperties.CalculateChildRowGoal(childRows, parentRows, activeRowGoal),
            PhysicalOperatorKind.Concatenation => ComputeConcatChildRowGoal(plan, childIndex, activeRowGoal, empiricalRowsMap),
            _ => 0.0,
        };
    }

    private static double ComputeConcatChildRowGoal(
        PhysicalPlanNode plan,
        int childIndex,
        double activeRowGoal,
        Dictionary<PhysicalPlanNode, double>? empiricalRowsMap)
    {
        var priorRows = 0.0;
        for (var i = 0; i < childIndex && i < plan.Children.Count; i++)
        {
            var prev = plan.Children[i];
            priorRows += empiricalRowsMap is not null && empiricalRowsMap.TryGetValue(prev, out var empPrev)
                ? empPrev
                : prev.EstimatedRows;
        }

        var remaining = activeRowGoal - priorRows;
        if (remaining <= 0.0)
        {
            return 0.0;
        }

        var target = plan.Children[childIndex];
        var targetRows = empiricalRowsMap is not null && empiricalRowsMap.TryGetValue(target, out var empTarget)
            ? empTarget
            : target.EstimatedRows;
        return remaining < targetRows ? Math.Max(1.0, remaining) : 0.0;
    }

    private static (double Rows, OperatorCost Cost) RecostNode(
        PhysicalPlanNode plan,
        List<PhysicalPlanNode> children,
        EmpiricalCardinalityContext empirical,
        CostModelContext ctx,
        double activeRowGoal)
    {
        var effectiveCtx = plan.IsParallel ? ctx : ctx with { EffectiveDop = 1 };
        var meta = plan.Details;
        var baseRows = meta.Table?.RowCount is > 0 ? (double)meta.Table.RowCount.Value : plan.EstimatedRows;
        if (meta.Table is not null
            && empirical.TableRowOverrides is not null
            && empirical.TableRowOverrides.TryGetValue(meta.Table.QualifiedName, out var tableOverride))
        {
            baseRows = Math.Max(1.0, tableOverride);
        }

        return plan.Kind switch
        {
            PhysicalOperatorKind.TableScan or PhysicalOperatorKind.ClusteredIndexScan or PhysicalOperatorKind.IndexScan
                => RecostScanOrSeek(plan, baseRows, isSeek: false, empirical, effectiveCtx, activeRowGoal),
            PhysicalOperatorKind.ClusteredIndexSeek or PhysicalOperatorKind.IndexSeek
                => RecostScanOrSeek(plan, baseRows, isSeek: true, empirical, effectiveCtx, activeRowGoal),
            PhysicalOperatorKind.KeyLookup => RecostKeyLookup(plan, children, baseRows, empirical, effectiveCtx, activeRowGoal),
            PhysicalOperatorKind.ConstantScan => (plan.EstimatedRows, OperatorCostModel.CostConstantScan(plan.EstimatedRows, effectiveCtx)),
            PhysicalOperatorKind.WindowAggregate => (children[0].EstimatedRows, OperatorCostModel.CostWindowAggregate(children[0].Cost, children[0].EstimatedRows, effectiveCtx, plan.IsBatchMode)),
            PhysicalOperatorKind.Filter => RecostFilter(plan, children[0], empirical, activeRowGoal),
            PhysicalOperatorKind.NestedLoopsJoin => RecostNestedLoops(plan, children, empirical, effectiveCtx, activeRowGoal),
            PhysicalOperatorKind.HashJoin => RecostHashJoin(plan, children, empirical, effectiveCtx, activeRowGoal),
            PhysicalOperatorKind.MergeJoin => RecostMergeJoin(plan, children, empirical, effectiveCtx, activeRowGoal),
            PhysicalOperatorKind.Sort => RecostSort(plan, children[0], effectiveCtx),
            PhysicalOperatorKind.StreamAggregate => RecostStreamAgg(plan, children[0], effectiveCtx, activeRowGoal),
            PhysicalOperatorKind.HashAggregate => RecostHashAgg(plan, children[0], effectiveCtx),
            PhysicalOperatorKind.Top => RecostTop(plan, children[0], effectiveCtx),
            PhysicalOperatorKind.TableSpool when children.Count > 0 => (children[0].EstimatedRows, OperatorCostModel.CostTableSpool(children[0].Cost, children[0].EstimatedRows, children[0].AverageRowBytes, Math.Max(1, children[0].AverageRowBytes / 8), effectiveCtx)),
            PhysicalOperatorKind.Concatenation => RecostConcatenation(children, effectiveCtx, activeRowGoal),
            PhysicalOperatorKind.ParallelExchange => RecostParallelExchange(plan, children[0], ctx),
            _ => (plan.EstimatedRows, plan.Cost),
        };
    }

    private static (double Rows, OperatorCost Cost) RecostScanOrSeek(
        PhysicalPlanNode plan,
        double baseRows,
        bool isSeek,
        EmpiricalCardinalityContext empirical,
        CostModelContext ctx,
        double activeRowGoal)
    {
        var meta = plan.Details;
        var totalPages = Math.Max(1.0, meta.Index?.PageCount ?? meta.Table?.DataPageCount ?? Math.Ceiling(baseRows / 20.0));
        var rowGoal = activeRowGoal > 0.0 ? activeRowGoal : plan.ActiveRowGoal;
        if (isSeek)
        {
            var seekPred = meta.SeekPredicate ?? meta.Predicate;
            var fallbackSeekRows = meta.SeekPredicate is not null && meta.ResidualPredicate is not null && meta.Table is not null
                && FilterCardinalityEstimator.TryEstimateRows(meta.Table, meta.SeekPredicate, CardinalityModelOptions.New(ctx.CompatibilityLevel), out var seekEstimate)
                ? seekEstimate
                : plan.EstimatedRows;
            var rawSeekRows = Math.Min(baseRows, ResolveEmpiricalFilteredRows(meta.Table, seekPred, fallbackSeekRows, baseRows, empirical));
            var returned = meta.Predicate ?? (meta.ResidualPredicate is null ? meta.SeekPredicate : null);
            var outRows = Math.Min(baseRows, ResolveEmpiricalFilteredRows(meta.Table, returned, plan.EstimatedRows, baseRows, empirical));
            var seekRows = rowGoal > 0.0 && rowGoal < outRows
                ? Math.Max(1.0, rawSeekRows * Math.Clamp(rowGoal / Math.Max(1.0, outRows), 0.0, 1.0))
                : rawSeekRows;
            var cost = OperatorCostModel.CostRangeScanOrSeek(seekRows, baseRows, totalPages, isSeek: true, ctx);
            return (outRows, cost);
        }

        if (meta.Predicate is not null)
        {
            var filteredOut = Math.Min(baseRows, ResolveEmpiricalFilteredRows(meta.Table, meta.Predicate, plan.EstimatedRows, baseRows, empirical));
            double scanRowsToRead;
            if (activeRowGoal > 0.0)
            {
                var goalRead = PhysicalProperties.CalculateChildRowGoal(baseRows, filteredOut, activeRowGoal);
                scanRowsToRead = goalRead > 0.0 ? goalRead : baseRows;
            }
            else if (plan.ActiveRowGoal > 0.0 && plan.ActiveRowGoal < baseRows)
            {
                scanRowsToRead = Math.Clamp(plan.ActiveRowGoal * (Math.Max(1.0, plan.EstimatedRows) / Math.Max(1.0, filteredOut)), 1.0, baseRows);
            }
            else
            {
                scanRowsToRead = baseRows;
            }

            var isPartial = scanRowsToRead < baseRows;
            var scanCost = OperatorCostModel.CostRangeScanOrSeek(scanRowsToRead, baseRows, totalPages, isSeek: isPartial, ctx);
            return (filteredOut, scanCost);
        }

        var partialScan = rowGoal > 0.0 && rowGoal < baseRows;
        var plainRowsToRead = partialScan ? Math.Max(1.0, rowGoal) : baseRows;
        var plainScanCost = OperatorCostModel.CostRangeScanOrSeek(plainRowsToRead, baseRows, totalPages, isSeek: partialScan, ctx);
        return (baseRows, plainScanCost);
    }

    private static (double Rows, OperatorCost Cost) RecostKeyLookup(
        PhysicalPlanNode plan,
        List<PhysicalPlanNode> children,
        double baseRows,
        EmpiricalCardinalityContext empirical,
        CostModelContext ctx,
        double activeRowGoal)
    {
        var meta = plan.Details;
        var totalPages = Math.Max(1.0, meta.Table?.DataPageCount ?? Math.Ceiling(baseRows / 20.0));
        if (children.Count > 0)
        {
            var seekChild = children[0];
            var hasEmpiricalTableOverride = meta.Table is not null
                && empirical.TableRowOverrides is not null
                && empirical.TableRowOverrides.ContainsKey(meta.Table.QualifiedName);
            var correlatedRows = hasEmpiricalTableOverride
                ? seekChild.EstimatedRows
                : (meta.CorrelatedInnerRowsPerExec ?? seekChild.EstimatedRows);
            var effectiveGoal = activeRowGoal > 0.0 ? activeRowGoal : plan.ActiveRowGoal;
            if (effectiveGoal > 0.0 && effectiveGoal < correlatedRows)
            {
                correlatedRows = effectiveGoal;
            }
            var lookupCost = OperatorCostModel.CostKeyOrRidLookup(correlatedRows, totalPages, isOrdered: meta.IsOrderedLookup, ctx);

            var combined = new OperatorCost(
                seekChild.Cost.IoCost + lookupCost.IoCost,
                seekChild.Cost.CpuCost + lookupCost.CpuCost,
                seekChild.Cost.SubtreeCost + lookupCost.SubtreeCost,
                seekChild.Cost.MemoryGrantKb + lookupCost.MemoryGrantKb,
                seekChild.Cost.SpillIoCost + lookupCost.SpillIoCost,
                0.0,
                seekChild.Cost.EffectiveSubtreeIoCost + lookupCost.EffectiveSubtreeIoCost);
            return (Math.Max(1.0, correlatedRows), combined);
        }

        var lookupPred = meta.SeekPredicate ?? meta.Predicate;
        var lookupRows = ResolveEmpiricalFilteredRows(meta.Table, lookupPred, plan.EstimatedRows, baseRows, empirical);
        var cost = OperatorCostModel.CostKeyOrRidLookup(lookupRows, totalPages, isOrdered: meta.IsOrderedLookup, ctx);

        var outRows = ResolveEmpiricalFilteredRows(meta.Table, meta.Predicate, plan.EstimatedRows, baseRows, empirical);
        return (outRows, cost);
    }

    private static (double Rows, OperatorCost Cost) RecostFilter(
        PhysicalPlanNode plan,
        PhysicalPlanNode child,
        EmpiricalCardinalityContext empirical,
        double activeRowGoal)
    {
        var meta = plan.Details;
        var outRows = ResolveEmpiricalFilteredRows(meta.Table, meta.Predicate, plan.EstimatedRows, child.EstimatedRows, empirical);
        var childGoal = activeRowGoal > 0.0
            ? PhysicalProperties.CalculateChildRowGoal(child.EstimatedRows, outRows, activeRowGoal)
            : 0.0;
        var effectiveIn = childGoal > 0.0 && childGoal < child.EstimatedRows ? childGoal : child.EstimatedRows;
        var compiledChild = plan.Children[0];
        var local = (plan.Cost.SubtreeCost - compiledChild.Cost.SubtreeCost) * (effectiveIn / Math.Max(1.0, compiledChild.EstimatedRows));
        var cost = new OperatorCost(
            0.0,
            local,
            child.Cost.SubtreeCost + local,
            child.Cost.MemoryGrantKb,
            child.Cost.SpillIoCost,
            0.0,
            child.Cost.EffectiveSubtreeIoCost);
        return (outRows, cost);
    }

    private static (double Rows, OperatorCost Cost) RecostConcatenation(
        List<PhysicalPlanNode> children,
        CostModelContext ctx,
        double activeRowGoal)
    {
        var totalRows = children.Sum(c => c.EstimatedRows);
        var hasGoal = activeRowGoal > 0.0 && activeRowGoal < totalRows;
        var effectiveRows = hasGoal ? Math.Max(1.0, activeRowGoal) : Math.Max(1.0, totalRows);
        var dop = Math.Max(1, ctx.EffectiveDop);
        var cpu = (effectiveRows * CostConstants.TopCpuPerRow) / dop;
        var subtree = cpu;
        var subtreeIo = 0.0;
        var maxGrant = 0.0;
        var spill = 0.0;
        var cumulative = 0.0;
        foreach (var child in children)
        {
            if (hasGoal && cumulative >= activeRowGoal)
            {
                break;
            }

            subtree += child.Cost.SubtreeCost;
            subtreeIo += child.Cost.EffectiveSubtreeIoCost;
            maxGrant = Math.Max(maxGrant, child.Cost.MemoryGrantKb);
            spill += child.Cost.SpillIoCost;
            cumulative += child.EstimatedRows;
        }

        return (totalRows, new OperatorCost(0.0, cpu, subtree, maxGrant, spill, 0.0, subtreeIo));
    }

    private static (double Rows, OperatorCost Cost) RecostNestedLoops(
        PhysicalPlanNode plan,
        List<PhysicalPlanNode> children,
        EmpiricalCardinalityContext empirical,
        CostModelContext ctx,
        double activeRowGoal)
    {
        var outer = children[0];
        var inner = children[1];
        if (inner.Kind == PhysicalOperatorKind.KeyLookup && inner.Children.Count == 0)
        {
            var lookupTable = plan.Details.Table ?? inner.Details.Table;
            var lookupPred = plan.Details.Predicate ?? inner.Details.Predicate;
            var statisticsRows = lookupTable?.RowCount is > 0 ? (double)lookupTable.RowCount.Value : outer.EstimatedRows;
            var tableBaseRows = lookupTable is not null
                && empirical.TableRowOverrides is not null
                && empirical.TableRowOverrides.TryGetValue(lookupTable.QualifiedName, out var lookupTableOverride)
                ? Math.Max(1.0, lookupTableOverride)
                : statisticsRows;
            var finalRows = lookupPred is not null
                ? ResolveEmpiricalFilteredRows(lookupTable, lookupPred, plan.EstimatedRows, tableBaseRows, empirical)
                : outer.EstimatedRows;
            var outerGoal = activeRowGoal > 0.0
                ? PhysicalProperties.CalculateChildRowGoal(outer.EstimatedRows, Math.Max(1.0, finalRows), activeRowGoal)
                : 0.0;
            var lookupInputRows = outerGoal > 0.0 && outerGoal < outer.EstimatedRows ? outerGoal : outer.EstimatedRows;
            var innerTable = inner.Details.Table;
            var tableRows = innerTable is not null
                && empirical.TableRowOverrides is not null
                && empirical.TableRowOverrides.TryGetValue(innerTable.QualifiedName, out var ov)
                ? ov
                : (innerTable?.RowCount ?? 2000.0);
            var innerPages = Math.Max(1.0, innerTable?.DataPageCount ?? Math.Ceiling(tableRows / 20.0));
            var lookupCost = OperatorCostModel.CostKeyOrRidLookup(lookupInputRows, innerPages, isOrdered: inner.Details.IsOrderedLookup, ctx);

            var nlLocal = OperatorCostModel.CostNestedLoopsJoin(
                new JoinChildInput(outer.Cost, lookupInputRows, outer.AverageRowBytes),
                OperatorCost.Zero,
                ctx);
            var combined = new OperatorCost(
                outer.Cost.IoCost + lookupCost.IoCost,
                outer.Cost.CpuCost + lookupCost.CpuCost + nlLocal.LocalCost,
                outer.Cost.SubtreeCost + lookupCost.SubtreeCost + nlLocal.LocalCost,
                outer.Cost.MemoryGrantKb,
                outer.Cost.SpillIoCost,
                0.0,
                outer.Cost.EffectiveSubtreeIoCost + lookupCost.EffectiveSubtreeIoCost);
            return (Math.Max(1.0, finalRows), combined);
        }

        var outRows = ResolveEmpiricalJoinRows(plan, outer, inner, outer.EstimatedRows, inner.EstimatedRows, empirical);
        var joinOuterGoal = activeRowGoal > 0.0
            ? PhysicalProperties.CalculateChildRowGoal(outer.EstimatedRows, outRows, activeRowGoal)
            : 0.0;
        var effectiveOuterRows = joinOuterGoal > 0.0 && joinOuterGoal < outer.EstimatedRows ? joinOuterGoal : outer.EstimatedRows;
        var isCorrelatedSeek = inner.Details.CorrelatedInnerRowsPerExec is not null;
        if (isCorrelatedSeek)
        {
            var outerRows = Math.Max(1.0, effectiveOuterRows);
            var compiledOuterRows = Math.Max(1.0, plan.Children[0].EstimatedRows);
            var outerGrowthRatio = outerRows / compiledOuterRows;
            var scaledDistinctOuter = inner.Details.CorrelatedDistinctOuterKeys is { } compiledDistinct
                ? Math.Clamp(compiledDistinct * outerGrowthRatio, 1.0, outerRows)
                : outerRows;
            var innerTable = inner.Details.Table;
            var idxPages = Math.Max(1.0, inner.Details.Index?.PageCount ?? 1.0);
            var tablePages = Math.Max(1.0, innerTable?.DataPageCount ?? idxPages);
            var seekPages = inner.Kind == PhysicalOperatorKind.KeyLookup
                ? idxPages
                : Math.Max(1.0, inner.Details.Index?.PageCount ?? innerTable?.DataPageCount ?? 100.0);
            var eqJoinKeys = plan.Details.JoinPredicates?
                .Where(p => p.Operator == ComparisonOperator.Equal)
                .Select(p => new SortKey(p.LeftColumnName))
                .ToList();
            var isOuterOrdered = eqJoinKeys is { Count: > 0 }
                && PhysicalProperties.OrderSatisfies(outer.DeliveredOrder, eqJoinKeys, outer.EqualityBoundColumns, allowBackwardScan: true);
            var (rebindFactor, rewindFactor) = OperatorCostModel.ComputeCorrelatedIoFactors(
                outerRows, scaledDistinctOuter, seekPages, isOrdered: isOuterOrdered, cachedPages: ctx.EstimatedPagesCached);
            var compiledInnerPerExec = inner.Details.CorrelatedInnerRowsPerExec!.Value;
            var empiricalInnerPerExec = Math.Abs(outRows - plan.EstimatedRows) > 1e-6 || Math.Abs(outer.EstimatedRows - compiledOuterRows) > 1e-6
                ? Math.Max(1.0, outRows / Math.Max(1.0, outer.EstimatedRows))
                : compiledInnerPerExec;
            var effectiveInnerCost = inner.Cost;
            var seekSingleIo = inner.Kind == PhysicalOperatorKind.KeyLookup && inner.Children.Count > 0
                ? inner.Children[0].Cost.EffectiveSubtreeIoCost
                : inner.Cost.EffectiveSubtreeIoCost;
            if (Math.Abs(empiricalInnerPerExec - compiledInnerPerExec) > 1e-6 && innerTable is not null)
            {
                var innerBaseRows = empirical.TableRowOverrides is not null
                    && empirical.TableRowOverrides.TryGetValue(innerTable.QualifiedName, out var innerOv)
                    ? Math.Max(1.0, innerOv)
                    : Math.Max(1.0, innerTable.RowCount ?? empiricalInnerPerExec);
                var seekCost = OperatorCostModel.CostRangeScanOrSeek(empiricalInnerPerExec, innerBaseRows, idxPages, isSeek: true, ctx);
                seekSingleIo = seekCost.EffectiveSubtreeIoCost;
                if (inner.Kind == PhysicalOperatorKind.KeyLookup)
                {
                    var lookupCost = OperatorCostModel.CostKeyOrRidLookup(empiricalInnerPerExec, tablePages, isOrdered: inner.Details.IsOrderedLookup, ctx);

                    effectiveInnerCost = new OperatorCost(
                        seekCost.IoCost + lookupCost.IoCost,
                        seekCost.CpuCost + lookupCost.CpuCost,
                        seekCost.SubtreeCost + lookupCost.SubtreeCost,
                        seekCost.MemoryGrantKb + lookupCost.MemoryGrantKb,
                        seekCost.SpillIoCost + lookupCost.SpillIoCost,
                        0.0,
                        seekCost.EffectiveSubtreeIoCost + lookupCost.EffectiveSubtreeIoCost);
                }
                else
                {
                    effectiveInnerCost = seekCost;
                }
            }

            double? totalInnerIoOverride = null;
            if (inner.Kind == PhysicalOperatorKind.KeyLookup)
            {
                var safeDistinct = Math.Clamp(scaledDistinctOuter, 1.0, outerRows);
                var rebinds = Math.Max(0.0, safeDistinct - 1.0);
                var rewinds = Math.Max(0.0, outerRows - safeDistinct);
                var seekTotalIo = seekSingleIo
                    + rebinds * seekSingleIo * Math.Clamp(rebindFactor, 0.0, 1.0)
                    + rewinds * seekSingleIo * Math.Clamp(rewindFactor, 0.0, 1.0);
                var totalLookups = Math.Max(1.0, outerRows * empiricalInnerPerExec);
                var distinctLookups = Math.Clamp(safeDistinct * empiricalInnerPerExec, 1.0, totalLookups);
                var lookupPhysIos = OperatorCostModel.ComputePhysicalIOs(totalLookups, distinctLookups, tablePages, ctx.EstimatedPagesCached, isOrdered: inner.Details.IsOrderedLookup);
                totalInnerIoOverride = seekTotalIo + lookupPhysIos * CostConstants.RandomReadIo;
            }

            var correlatedCost = OperatorCostModel.CostNestedLoopsJoin(
                new JoinChildInput(outer.Cost, outerRows, outer.AverageRowBytes),
                effectiveInnerCost,
                ctx,
                new NestedLoopsOptions(
                    InnerRebindIoFactor: rebindFactor,
                    InnerRewindIoFactor: rewindFactor,
                    IsCorrelated: true,
                    DistinctOuterKeys: scaledDistinctOuter,
                    InnerRowsPerExecution: empiricalInnerPerExec,
                    TotalInnerIoOverride: totalInnerIoOverride));
            return (outRows, correlatedCost);
        }

        if (inner.Kind == PhysicalOperatorKind.TableSpool)
        {
            var outerRows = Math.Max(1.0, effectiveOuterRows);
            var dop = Math.Max(1, ctx.EffectiveDop);
            var rewindCpuPerRow = CostConstants.SpoolReadCpuPerRowLegacy;
            var numCols = Math.Max(1, inner.AverageRowBytes / 8);
            var perRewindCpu = Math.Max(1.0, inner.EstimatedRows) * (rewindCpuPerRow + numCols * CostConstants.ComputeScalarCpuPerRow);
            var totalRewindCpu = (Math.Max(0.0, outerRows - 1.0) * perRewindCpu) / dop;
            var nlLocal = OperatorCostModel.CostNestedLoopsJoin(
                new JoinChildInput(outer.Cost, outerRows, outer.AverageRowBytes),
                OperatorCost.Zero,
                ctx,
                new NestedLoopsOptions(InnerRowsPerExecution: inner.EstimatedRows));
            var spooledCost = new OperatorCost(
                outer.Cost.IoCost + inner.Cost.IoCost,
                outer.Cost.CpuCost + inner.Cost.CpuCost + totalRewindCpu + nlLocal.LocalCost,
                outer.Cost.SubtreeCost + inner.Cost.SubtreeCost + totalRewindCpu + nlLocal.LocalCost,
                outer.Cost.MemoryGrantKb + inner.Cost.MemoryGrantKb,
                outer.Cost.SpillIoCost + inner.Cost.SpillIoCost,
                0.0,
                outer.Cost.EffectiveSubtreeIoCost + inner.Cost.EffectiveSubtreeIoCost);
            return (outRows, spooledCost);
        }

        var unindexedInnerPages = Math.Max(
            1.0,
            inner.Details.Table?.DataPageCount
            ?? Math.Ceiling((inner.EstimatedRows * Math.Max(8, inner.AverageRowBytes)) / CostConstants.PageSizeBytes));
        var rewindIoFactor = unindexedInnerPages > ctx.EstimatedPagesCached
            ? Math.Clamp((unindexedInnerPages - ctx.EstimatedPagesCached) / unindexedInnerPages, 0.0, 1.0)
            : 0.0;
        var nlCost = OperatorCostModel.CostNestedLoopsJoin(
            new JoinChildInput(outer.Cost, effectiveOuterRows, outer.AverageRowBytes),
            inner.Cost,
            ctx,
            new NestedLoopsOptions(
                InnerRebindIoFactor: 0.0,
                InnerRewindIoFactor: rewindIoFactor,
                IsCorrelated: false,
                DistinctOuterKeys: 1.0,
                InnerRowsPerExecution: inner.EstimatedRows));
        return (outRows, nlCost);
    }

    private static (double Rows, OperatorCost Cost) RecostParallelExchange(
        PhysicalPlanNode plan,
        PhysicalPlanNode child,
        CostModelContext ctx)
    {
        var meta = plan.Details;
        var dop = plan.IsParallel ? Math.Max(1, ctx.EffectiveDop) : Math.Max(2, ctx.EffectiveDop);
        var isBroadcast = string.Equals(plan.Description, "Parallelism(DistributeStreams)", StringComparison.Ordinal);
        var exchRows = isBroadcast ? child.EstimatedRows * dop : child.EstimatedRows;
        var cost = OperatorCostModel.CostExchange(
            child.Cost,
            exchRows,
            child.AverageRowBytes,
            meta.ExchangeOutputColumns,
            dop,
            new ExchangeOptions(
                IsOrderPreserving: plan.DeliveredOrder.Count > 0,
                HashKeyBytes: meta.ExchangeHashKeyBytes,
                HashKeyColumns: meta.ExchangeHashKeyColumns,
                CompatibilityLevel: ctx.CompatibilityLevel));
        return (exchRows, cost);
    }

    private static double? RecostIndexIntersectionInputs(
        PhysicalPlanNode plan,
        List<PhysicalPlanNode> children,
        EmpiricalCardinalityContext empirical,
        CostModelContext ctx)
    {
        if (!plan.Details.IsIndexIntersection)
        {
            return null;
        }

        var predicates = new List<IFilterPredicate>();
        CatalogTable? table = null;
        foreach (var child in plan.Children)
        {
            table = CollectAccessPredicates(child, predicates) ?? table;
        }

        if (table is null)
        {
            return null;
        }

        var baseRows = empirical.TableRowOverrides is not null && empirical.TableRowOverrides.TryGetValue(table.QualifiedName, out var tableOverride)
            ? Math.Max(1.0, tableOverride)
            : Math.Max(1.0, table.RowCount ?? plan.EstimatedRows);
        var rows = Math.Min(baseRows, ResolveEmpiricalFilteredRows(table, new AndFilterPredicate(predicates), plan.EstimatedRows, baseRows, empirical));
        for (var i = 0; i < children.Count; i++)
        {
            children[i] = RaiseAccessRows(children[i], rows, baseRows, ctx);
        }

        return rows;
    }

    private static CatalogTable? CollectAccessPredicates(PhysicalPlanNode node, List<IFilterPredicate> predicates)
    {
        if (node.Children.Count == 0)
        {
            AddConjuncts(node.Details.SeekPredicate, predicates);
            AddConjuncts(node.Details.ResidualPredicate, predicates);
            AddConjuncts(node.Details.Predicate, predicates);
            return node.Details.Table;
        }

        CatalogTable? table = null;
        foreach (var child in node.Children)
        {
            table = CollectAccessPredicates(child, predicates) ?? table;
        }

        return table;
    }

    private static void AddConjuncts(IFilterPredicate? predicate, List<IFilterPredicate> predicates)
    {
        if (predicate is AndFilterPredicate and)
        {
            foreach (var child in and.Children)
            {
                AddConjuncts(child, predicates);
            }
        }
        else if (predicate is not null && !predicates.Contains(predicate))
        {
            predicates.Add(predicate);
        }
    }

    private static PhysicalPlanNode RaiseAccessRows(PhysicalPlanNode node, double rows, double baseRows, CostModelContext ctx)
    {
        if (node.EstimatedRows >= rows)
        {
            return node;
        }

        if (node.Kind is PhysicalOperatorKind.IndexSeek or PhysicalOperatorKind.ClusteredIndexSeek)
        {
            var pages = Math.Max(1.0, node.Details.Index?.PageCount ?? node.Details.Table?.DataPageCount ?? Math.Ceiling(baseRows / 20.0));
            return node with
            {
                EstimatedRows = rows,
                Cost = OperatorCostModel.CostRangeScanOrSeek(rows, baseRows, pages, isSeek: true, ctx),
            };
        }

        if (node.Kind == PhysicalOperatorKind.Sort)
        {
            var child = RaiseAccessRows(node.Children[0], rows, baseRows, ctx);
            return node with
            {
                EstimatedRows = child.EstimatedRows,
                Cost = OperatorCostModel.CostSort(child.Cost, child.EstimatedRows, child.AverageRowBytes, ctx),
                Children = [child],
            };
        }

        return node;
    }

    private static (double Rows, OperatorCost Cost) RecostHashJoin(
        PhysicalPlanNode plan,
        List<PhysicalPlanNode> children,
        EmpiricalCardinalityContext empirical,
        CostModelContext ctx,
        double activeRowGoal)
    {
        var intersectionRows = RecostIndexIntersectionInputs(plan, children, empirical, ctx);
        var build = children[0];
        var probe = children[1];
        var outRows = intersectionRows ?? ResolveEmpiricalJoinRows(plan, build, probe, build.EstimatedRows, probe.EstimatedRows, empirical);
        var joinKind = plan.Details.JoinKind ?? JoinKind.Inner;
        var rowGoal = activeRowGoal > 0.0 && activeRowGoal < outRows ? activeRowGoal : 0.0;
        var residualScale = outRows / Math.Max(1.0, plan.EstimatedRows);
        var withoutResidual = plan.Details.JoinWithoutResidual is { } compiled
            ? new JoinWithoutResidualEstimate(
                compiled.OutputCard * residualScale,
                compiled.LeftAntiCard * residualScale,
                compiled.RightAntiCard * residualScale)
            : (JoinWithoutResidualEstimate?)null;
        var grantKb = CapCompiledGrantKb(plan.Details.CompiledMemoryGrantKb, ctx);
        var cost = OperatorCostModel.CostHashJoin(
            new JoinChildInput(build.Cost, build.EstimatedRows, build.AverageRowBytes),
            new JoinChildInput(probe.Cost, probe.EstimatedRows, probe.AverageRowBytes),
            outRows,
            ctx,
            new HashJoinOptions(plan.Details.KeyColumnCount, joinKind, grantKb, plan.IsBatchMode)
            {
                PredicateUnits = plan.Details.JoinPredicateUnits,
                WithoutResidual = withoutResidual,
                BitmapExponent = plan.Details.OutputBitmapExponent,
                RowGoal = rowGoal > 0.0
                    ? EngineAccessHelper.ResolveHashJoinRowGoal(
                        joinKind, probe.EstimatedRows, outRows, rowGoal, withoutResidual, plan.Details.OutputBitmapExponent)
                    : null,
            });
        return (outRows, cost);
    }

    private static (double Rows, OperatorCost Cost) RecostMergeJoin(
        PhysicalPlanNode plan,
        List<PhysicalPlanNode> children,
        EmpiricalCardinalityContext empirical,
        CostModelContext ctx,
        double activeRowGoal)
    {
        var intersectionRows = RecostIndexIntersectionInputs(plan, children, empirical, ctx);
        var left = children[0];
        var right = children[1];
        var outRows = intersectionRows ?? ResolveEmpiricalJoinRows(plan, left, right, left.EstimatedRows, right.EstimatedRows, empirical);
        var rowGoal = activeRowGoal > 0.0 && activeRowGoal < outRows ? activeRowGoal : 0.0;
        var effectiveLeft = left.EstimatedRows;
        var effectiveRight = right.EstimatedRows;
        var compiledLeftRows = Math.Max(1.0, plan.Children[0].EstimatedRows);
        var compiledRightRows = plan.Children.Count > 1 ? Math.Max(1.0, plan.Children[1].EstimatedRows) : 1.0;
        var leftDistinct = Math.Min(effectiveLeft, (plan.Details.MergeLeftDistinct ?? compiledLeftRows) * Math.Max(1.0, effectiveLeft / compiledLeftRows));
        var rightDistinct = Math.Min(effectiveRight, (plan.Details.MergeRightDistinct ?? compiledRightRows) * Math.Max(1.0, effectiveRight / compiledRightRows));
        var residualScale = outRows / Math.Max(1.0, plan.EstimatedRows);
        var withoutResidual = plan.Details.JoinWithoutResidual is { } compiled
            ? new JoinWithoutResidualEstimate(
                compiled.OutputCard * residualScale,
                compiled.LeftAntiCard * residualScale,
                compiled.RightAntiCard * residualScale)
            : (JoinWithoutResidualEstimate?)null;
        var cost = OperatorCostModel.CostMergeJoin(
            new JoinChildInput(left.Cost, effectiveLeft, left.AverageRowBytes),
            new JoinChildInput(right.Cost, effectiveRight, right.AverageRowBytes),
            outRows,
            ctx,
            new MergeJoinOptions(
                plan.Details.JoinKind ?? JoinKind.Inner,
                plan.Details.IsManyToMany,
                leftDistinct,
                rightDistinct,
                RowGoal: rowGoal,
                KeyColumnCount: plan.Details.KeyColumnCount,
                HasResidual: plan.Details.HasResidual,
                WithoutResidual: withoutResidual,
                PredicateUnits: plan.Details.JoinPredicateUnits));
        return (outRows, cost);
    }

    private static (double Rows, OperatorCost Cost) RecostSort(
        PhysicalPlanNode plan,
        PhysicalPlanNode child,
        CostModelContext ctx)
    {
        var grantKb = CapCompiledGrantKb(plan.Details.CompiledMemoryGrantKb, ctx);
        double? distinctRows = plan.Details.IsDistinctSort ? EstimateGroupCount(plan, child) : null;
        var cost = OperatorCostModel.CostSort(
            child.Cost,
            child.EstimatedRows,
            plan.AverageRowBytes,
            ctx,
            new SortOptions(plan.Details.IsTopNSort, plan.Details.TopN, grantKb, plan.IsBatchMode, OutputRows: distinctRows));
        var keptRows = distinctRows ?? child.EstimatedRows;
        var outRows = plan.Details.IsTopNSort && plan.Details.TopN is > 0
            ? Math.Min(plan.Details.TopN.Value, child.EstimatedRows)
            : keptRows;
        return (outRows, cost);
    }

    private static (double Rows, OperatorCost Cost) RecostTop(
        PhysicalPlanNode plan,
        PhysicalPlanNode child,
        CostModelContext ctx)
    {
        var meta = plan.Details;
        var cap = meta.TopN is > 0 ? Math.Min(meta.TopN.Value, child.EstimatedRows) : Math.Min(plan.EstimatedRows, child.EstimatedRows);
        var cost = OperatorCostModel.CostTop(child.Cost, cap, meta.Offset ?? 0L, ctx);
        return (cap, cost);
    }

    private static (double Rows, OperatorCost Cost) RecostStreamAgg(
        PhysicalPlanNode plan,
        PhysicalPlanNode child,
        CostModelContext ctx,
        double activeRowGoal)
    {
        var groups = (plan.Details.GroupByColumns?.Count ?? 0) == 0
            ? 1.0
            : EstimateGroupCount(plan, child);

        var rowGoal = activeRowGoal > 0.0 && activeRowGoal < groups ? activeRowGoal : 0.0;
        var cost = OperatorCostModel.CostStreamAggregate(child.Cost, child.EstimatedRows, groups, plan.Details.HasAggregateExpressions, ctx, rowGoal);
        return (groups, cost);
    }

    private static (double Rows, OperatorCost Cost) RecostHashAgg(
        PhysicalPlanNode plan,
        PhysicalPlanNode child,
        CostModelContext ctx)
    {
        var groups = EstimateGroupCount(plan, child);
        var grantKb = CapCompiledGrantKb(plan.Details.CompiledMemoryGrantKb, ctx);
        var cost = OperatorCostModel.CostHashAggregate(
            child.Cost,
            child.EstimatedRows,
            groups,
            ctx,
            new HashAggregateOptions(plan.AverageRowBytes, plan.Details.KeyColumnCount, plan.Details.HasAggregateExpressions, grantKb, plan.IsBatchMode));
        return (groups, cost);
    }

    private static double EstimateGroupCount(PhysicalPlanNode plan, PhysicalPlanNode child)
    {
        var compiledChildRows = plan.Children.Count > 0 ? Math.Max(1.0, plan.Children[0].EstimatedRows) : 1.0;
        var growthRatio = child.EstimatedRows > compiledChildRows ? child.EstimatedRows / compiledChildRows : 1.0;
        return Math.Min(child.EstimatedRows, Math.Max(1.0, plan.EstimatedRows * growthRatio));
    }

    private static double? CapCompiledGrantKb(double compiledGrantKb, CostModelContext ctx)
    {
        if (compiledGrantKb <= 0.0)
        {
            return null;
        }

        var availKb = ctx.AvailableMemoryBytes / 1024.0;
        return availKb > 0.0 ? Math.Min(compiledGrantKb, availKb) : compiledGrantKb;
    }

    internal static double ResolveEmpiricalFilteredRows(
        CatalogTable? table,
        IFilterPredicate? predicate,
        double estimatedRows,
        double baseRows,
        EmpiricalCardinalityContext empirical)
    {
        if (table is null)
        {
            return Math.Max(1.0, estimatedRows);
        }

        if (TryResolveMultiColumnFilterRows(table, predicate, baseRows, empirical) is { } multiRows)
        {
            return multiRows;
        }

        if (TryResolveAscendingKeyRows(table, predicate, empirical) is { } ascRows)
        {
            return ascRows;
        }

        if (empirical.TableRowOverrides is not null
            && empirical.TableRowOverrides.TryGetValue(table.QualifiedName, out var tableOverride)
            && table.RowCount is > 0)
        {
            return Math.Max(1.0, estimatedRows * (Math.Max(1.0, tableOverride) / table.RowCount.Value));
        }

        return Math.Max(1.0, estimatedRows);
    }

    private static double? TryResolveMultiColumnFilterRows(
        CatalogTable table,
        IFilterPredicate? predicate,
        double baseRows,
        EmpiricalCardinalityContext empirical)
    {
        if (predicate is not AndFilterPredicate andPred || empirical.FilterSelectivityOverrides is null)
        {
            return null;
        }

        var eqPreds = andPred.Children
            .OfType<ColumnComparisonPredicate>()
            .Where(c => c.Operator == ComparisonOperator.Equal && IsOrderableEmpiricalColumn(table.FindColumn(c.ColumnName)))
            .ToList();
        var cols = eqPreds
            .Select(c => c.ColumnName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (cols.Count < 2)
        {
            return null;
        }

        var key = EmpiricalCardinalityContext.FilterKey(table.QualifiedName, cols);
        if (!empirical.FilterSelectivityOverrides.TryGetValue(key, out var multiSel))
        {
            return null;
        }

        var clampedMulti = CardinalityConstants.ClampSelectivity(multiSel);
        var extraPreds = andPred.Children.Where(c => !eqPreds.Contains(c)).ToList();
        if (extraPreds.Count == 0)
        {
            return Math.Max(1.0, baseRows * clampedMulti);
        }

        var defaultOpts = CardinalityModelOptions.New();
        var sels = new List<double>(extraPreds.Count + 1) { clampedMulti };
        foreach (var extra in extraPreds)
        {
            if (!FilterCardinalityEstimator.TryEstimateSelectivity(table, extra, defaultOpts, out var extraSel))
            {
                return null;
            }

            sels.Add(extraSel);
        }

        var combined = FilterCardinalityEstimator.CombineAnd(sels, defaultOpts);
        return Math.Max(1.0, baseRows * combined);
    }

    private static bool IsOrderableEmpiricalColumn(CatalogColumn? column)
    {
        if (column?.Type is null || column.Type.IsMax)
        {
            return false;
        }

        return column.Type.Category is not (SilentScan.Core.TypeInference.SqlTypeCategory.Text
            or SilentScan.Core.TypeInference.SqlTypeCategory.NText
            or SilentScan.Core.TypeInference.SqlTypeCategory.Image
            or SilentScan.Core.TypeInference.SqlTypeCategory.Xml
            or SilentScan.Core.TypeInference.SqlTypeCategory.Json
            or SilentScan.Core.TypeInference.SqlTypeCategory.Vector
            or SilentScan.Core.TypeInference.SqlTypeCategory.Geometry
            or SilentScan.Core.TypeInference.SqlTypeCategory.Geography
            or SilentScan.Core.TypeInference.SqlTypeCategory.HierarchyId
            or SilentScan.Core.TypeInference.SqlTypeCategory.SqlVariant);
    }

    private static double? TryResolveAscendingKeyRows(
        CatalogTable table,
        IFilterPredicate? predicate,
        EmpiricalCardinalityContext empirical)
    {
        if (empirical.AscendingKeyRowOverrides is null)
        {
            return null;
        }

        if (predicate is ColumnComparisonPredicate { IsUnknownVariable: false, ConstantValue: not null } cmp
            && cmp.Operator is ComparisonOperator.Equal or ComparisonOperator.GreaterThan or ComparisonOperator.GreaterThanOrEqual)
        {
            return TryResolveSingleAscendingKey(table, cmp, empirical);
        }

        if (predicate is OrFilterPredicate disjunction)
        {
            var total = 0.0;
            foreach (var child in disjunction.Children)
            {
                if (child is not ColumnComparisonPredicate { IsUnknownVariable: false, ConstantValue: not null, Operator: ComparisonOperator.Equal } arm
                    || TryResolveSingleAscendingKey(table, arm, empirical) is not { } armRows)
                {
                    return null;
                }

                total += armRows;
            }

            return total;
        }

        if (predicate is AndFilterPredicate andPred)
        {
            var defaultOpts = CardinalityModelOptions.New();
            var baseTableRows = Math.Max(1.0, table.RowCount ?? 1.0);
            for (var i = 0; i < andPred.Children.Count; i++)
            {
                if (andPred.Children[i] is ColumnComparisonPredicate { IsUnknownVariable: false, ConstantValue: not null } childCmp
                    && childCmp.Operator is ComparisonOperator.Equal or ComparisonOperator.GreaterThan or ComparisonOperator.GreaterThanOrEqual
                    && TryResolveSingleAscendingKey(table, childCmp, empirical) is { } ascRows)
                {
                    if (andPred.Children.Count == 1)
                    {
                        return ascRows;
                    }

                    var ascSel = CardinalityConstants.ClampSelectivity(ascRows / baseTableRows);
                    var sels = new List<double>(andPred.Children.Count) { ascSel };
                    for (var j = 0; j < andPred.Children.Count; j++)
                    {
                        if (j != i)
                        {
                            if (!FilterCardinalityEstimator.TryEstimateSelectivity(table, andPred.Children[j], defaultOpts, out var childSel))
                            {
                                return null;
                            }

                            sels.Add(childSel);
                        }
                    }

                    return Math.Max(1.0, baseTableRows * FilterCardinalityEstimator.CombineAnd(sels, defaultOpts));
                }
            }
        }

        return null;
    }

    private static double? TryResolveSingleAscendingKey(
        CatalogTable table,
        ColumnComparisonPredicate cmp,
        EmpiricalCardinalityContext empirical)
    {
        if (empirical.AscendingKeyRowOverrides is null)
        {
            return null;
        }

        var key = EmpiricalCardinalityContext.AscendingKey(table.QualifiedName, cmp.ColumnName);
        if (!empirical.AscendingKeyRowOverrides.TryGetValue(key, out var ascRows))
        {
            return null;
        }

        var stat = HistogramEvaluator.FindLeadingColumnStatistics(table, cmp.ColumnName);
        var maxKey = stat?.HistogramSteps.Select(s => s.RangeHighKey).LastOrDefault(k => k is not null);
        if (maxKey is null || HistogramEvaluator.CompareKeys(cmp.ConstantValue, maxKey) <= 0)
        {
            return null;
        }

        if (cmp.Operator == ComparisonOperator.Equal)
        {
            var distinct = HistogramEvaluator.DistinctCount(stat!, Math.Max(1.0, table.RowCount ?? 1.0));
            return Math.Max(1.0, ascRows / Math.Max(1.0, distinct));
        }

        return Math.Max(1.0, ascRows);
    }

    private static double ResolveEmpiricalJoinRows(
        PhysicalPlanNode plan,
        PhysicalPlanNode left,
        PhysicalPlanNode right,
        double leftRows,
        double rightRows,
        EmpiricalCardinalityContext empirical)
    {
        if (empirical.JoinRowOverrides is not null
            && plan.Details.JoinKind == JoinKind.Inner
            && plan.Details.JoinPredicates is { Count: 1 } preds)
        {
            var leftTable = UnwrapSingleTable(left);
            var rightTable = UnwrapSingleTable(right);
            var eq = preds[0].Operator == ComparisonOperator.Equal ? preds[0] : null;
            if (leftTable is not null && rightTable is not null && eq is not null)
            {
                var key = EmpiricalCardinalityContext.JoinKey(
                    leftTable.QualifiedName,
                    eq.LeftColumnName,
                    rightTable.QualifiedName,
                    eq.RightColumnName);
                if (empirical.JoinRowOverrides.TryGetValue(key, out var joinOverride))
                {
                    var leftBase = Math.Max(1.0, leftTable.RowCount ?? leftRows);
                    var rightBase = Math.Max(1.0, rightTable.RowCount ?? rightRows);
                    var leftScale = Math.Clamp(leftRows / leftBase, 0.0, 1.0);
                    var rightScale = right.Details.CorrelatedInnerRowsPerExec is not null
                        ? 1.0
                        : Math.Clamp(rightRows / rightBase, 0.0, 1.0);
                    return Math.Max(1.0, joinOverride * leftScale * rightScale);
                }
            }
        }

        if (plan.EstimatedRows > 0 && leftRows > 0 && rightRows > 0)
        {
            var compiledLeft = plan.Children.Count > 0 ? Math.Max(1.0, plan.Children[0].EstimatedRows) : leftRows;
            var compiledRight = plan.Children.Count > 1 ? Math.Max(1.0, plan.Children[1].EstimatedRows) : rightRows;
            var scale = (leftRows / compiledLeft) * (rightRows / compiledRight);
            return Math.Max(1.0, plan.EstimatedRows * scale);
        }

        return Math.Max(1.0, Math.Max(leftRows, rightRows));
    }

    private static CatalogTable? UnwrapSingleTable(PhysicalPlanNode node)
    {
        if (node.Kind is PhysicalOperatorKind.NestedLoopsJoin
            or PhysicalOperatorKind.HashJoin
            or PhysicalOperatorKind.MergeJoin
            or PhysicalOperatorKind.Concatenation)
        {
            return null;
        }

        if (node.Details.Table is { } table)
        {
            return table;
        }

        return node.Children.Count == 1 ? UnwrapSingleTable(node.Children[0]) : null;
    }

    private static EmpiricalCardinalityContext ScaleEmpirical(EmpiricalCardinalityContext empirical, double scaleFactor)
    {
        if (Math.Abs(scaleFactor - 1.0) <= 1e-9)
        {
            return empirical;
        }

        return new EmpiricalCardinalityContext(
            TableRowOverrides: ScaleDictionary(empirical.TableRowOverrides, scaleFactor),
            FilterSelectivityOverrides: empirical.FilterSelectivityOverrides,
            JoinRowOverrides: ScaleDictionary(empirical.JoinRowOverrides, scaleFactor),
            AscendingKeyRowOverrides: ScaleDictionary(empirical.AscendingKeyRowOverrides, scaleFactor));
    }

    private static IReadOnlyDictionary<string, double>? ScaleDictionary(IReadOnlyDictionary<string, double>? source, double scaleFactor)
    {
        if (source is null || source.Count == 0)
        {
            return source;
        }

        var scaled = new Dictionary<string, double>(source.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in source)
        {
            scaled[key] = value * scaleFactor;
        }

        return scaled;
    }

    public static PlanMigrationAssessment AnalyzeStatement(
        TSqlStatement statement,
        DatabaseCatalog catalog,
        PlanRegressionRequest request)
    {
        ArgumentNullException.ThrowIfNull(statement);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(request);

        var scaledCatalog = Math.Abs(request.ScaleFactor - 1.0) > 1e-9
            ? CatalogStatisticsScaler.ScaleCatalog(catalog, request.ScaleFactor)
            : catalog;
        var baseEmpirical = ScaleEmpirical(request.Empirical ?? EmpiricalCardinalityContext.Empty, request.ScaleFactor);
        return AnalyzePreparedStatement(statement, scaledCatalog, baseEmpirical, request.SourcePath, new BaseEstimators(request.CurrentOptions, request.TargetOptions), request.ScaleFactor, moduleName: null);
    }

    private readonly record struct BaseEstimators(CardinalityModelOptions BaseCurrentOptions, CardinalityModelOptions BaseTargetOptions);

    private static PlanMigrationAssessment AnalyzePreparedStatement(
        TSqlStatement statement,
        DatabaseCatalog scaledCatalog,
        EmpiricalCardinalityContext scaledEmpirical,
        string sourcePath,
        BaseEstimators baseEstimators,
        double scaleFactor,
        string? moduleName)
    {
        var (baseCurrentOptions, baseTargetOptions) = baseEstimators;

        var envModel = OptimizerEnvironment.From(scaledCatalog).ForStatement(statement, GetStatementHints(statement), moduleName);
        var hints = envModel.EffectiveHints;
        var statementMaxDop = StatementHints.MaxDopValue(hints);
        var batchModeDisabledByHint = StatementHints.UsesHint(hints, "DISALLOW_BATCH_MODE")
            || StatementHints.UsesHint(hints, "DISABLE_BATCH_MODE_ON_ROWSTORE")
            || StatementHints.QueryTraceOnFlags(hints).Contains(11080);

        var currentOptions = ApplyStatementHints(baseCurrentOptions, hints, scaledCatalog);
        var targetOptions = ApplyStatementHints(baseTargetOptions, hints, scaledCatalog);
        var oldCostCtx = CostModelContext.From(scaledCatalog, statementMaxDop, currentOptions.EffectiveCompatibilityLevel, batchModeDisabledByHint);
        var newCostCtx = CostModelContext.From(scaledCatalog, statementMaxDop, targetOptions.EffectiveCompatibilityLevel, batchModeDisabledByHint);

        var bound = SqlAlgebrizer.Bind(statement, scaledCatalog, moduleName);
        var matched = ComputedColumnMatching.Apply(bound, statement, scaledCatalog, moduleName);
        var normalized = QueryNormalizer.Normalize(matched, bound.ColRefs, scaledCatalog, hints: bound.QueryHints);
        if (normalized is RelUnmodeled unmodeled)
        {
            return new PlanMigrationAssessment(
                sourcePath,
                statement.StartLine,
                statement.StartColumn,
                PlanMigrationVerdict.Unmodeled,
                string.Empty,
                string.Empty,
                0.0,
                0.0,
                scaleFactor,
                null,
                null,
                unmodeled.Reason);
        }

        var registry = EngineRuleRegistry.CreateDefault();
        var hintList = hints as IReadOnlyList<OptimizerHint> ?? [.. hints];
        var oldResult = CascadesEngine.OptimizeRelOp(normalized, bound.ColRefs, currentOptions, oldCostCtx, registry, hintList, scaledCatalog);
        var newResult = CascadesEngine.OptimizeRelOp(normalized, bound.ColRefs, targetOptions, newCostCtx, registry, hintList, scaledCatalog);

        if (oldResult.IsUnmodeled || newResult.IsUnmodeled || oldResult.Plan is null || newResult.Plan is null)
        {
            return new PlanMigrationAssessment(
                sourcePath,
                statement.StartLine,
                statement.StartColumn,
                PlanMigrationVerdict.Unmodeled,
                string.Empty,
                string.Empty,
                0.0,
                0.0,
                scaleFactor,
                null,
                null,
                oldResult.UnmodeledReason ?? newResult.UnmodeledReason ?? "Unmodeled query shape.");
        }

        var oldSig = oldResult.Plan.Signature();
        var newSig = newResult.Plan.Signature();
        var oldRecosted = RecostPlan(oldResult.Plan, scaledEmpirical, newCostCtx);
        var newRecosted = RecostPlan(newResult.Plan, scaledEmpirical, newCostCtx);
        var oldTrue = oldRecosted.Cost.SubtreeCost;
        var newTrue = newRecosted.Cost.SubtreeCost;

        var sameShapeAndMode = PlansHaveSameShapeAndMode(oldResult.Plan, newResult.Plan);
        var hasUnbackedCeDivergence = !sameShapeAndMode && HasUnbackedCardinalityDivergence(
            currentOptions, targetOptions, oldResult.Plan, oldRecosted, newResult.Plan, newRecosted, scaledEmpirical);
        var verdict = ClassifyVerdict(sameShapeAndMode, hasUnbackedCeDivergence, oldTrue, newTrue);
        string? recommendedHint = null;
        double? fixedCost = null;

        if (verdict == PlanMigrationVerdict.Regression)
        {
            (recommendedHint, fixedCost) = FindBestFixHint(
                normalized,
                bound.ColRefs,
                new HintSearchEnvironment(registry, scaledCatalog, newCostCtx, scaledEmpirical),
                hints,
                new StatementParallelism(statementMaxDop, batchModeDisabledByHint),
                new HintEstimators(currentOptions, targetOptions),
                oldTrue);
        }

        var summary = BuildSummary(verdict, oldSig, newSig, oldTrue, newTrue, recommendedHint, fixedCost);
        return new PlanMigrationAssessment(
            sourcePath,
            statement.StartLine,
            statement.StartColumn,
            verdict,
            oldSig,
            newSig,
            oldTrue,
            newTrue,
            scaleFactor,
            recommendedHint,
            fixedCost,
            summary);
    }

    private static bool PlansHaveSameShapeAndMode(PhysicalPlanNode left, PhysicalPlanNode right)
    {
        if (!string.Equals(left.Description, right.Description, StringComparison.Ordinal)
            || left.IsBatchMode != right.IsBatchMode
            || left.IsParallel != right.IsParallel
            || left.Children.Count != right.Children.Count)
        {
            return false;
        }

        for (var i = 0; i < left.Children.Count; i++)
        {
            if (!PlansHaveSameShapeAndMode(left.Children[i], right.Children[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static bool HasUnbackedCardinalityDivergence(
        CardinalityModelOptions currentOptions,
        CardinalityModelOptions targetOptions,
        PhysicalPlanNode oldPlan,
        PhysicalPlanNode oldRecosted,
        PhysicalPlanNode newPlan,
        PhysicalPlanNode newRecosted,
        EmpiricalCardinalityContext empirical)
    {
        if (currentOptions.Estimator == targetOptions.Estimator
            && currentOptions.FilterStrategy == targetOptions.FilterStrategy
            && currentOptions.AssumeJoinPredicateDependsOnFilters == targetOptions.AssumeJoinPredicateDependsOnFilters
            && currentOptions.DeferredTableVariableCompilation == targetOptions.DeferredTableVariableCompilation
            && currentOptions.InterleavedExecutionEnabled == targetOptions.InterleavedExecutionEnabled
            && currentOptions.DisableAscendingKeyLogic == targetOptions.DisableAscendingKeyLogic
            && currentOptions.DisableOneRowFloor == targetOptions.DisableOneRowFloor
            && currentOptions.AssumeCorrelatedDistinctValues == targetOptions.AssumeCorrelatedDistinctValues
            && currentOptions.UseFineHistogramJoinAlignment == targetOptions.UseFineHistogramJoinAlignment
            && currentOptions.DisableRedundantFilterJoinAdjustment == targetOptions.DisableRedundantFilterJoinAdjustment
            && currentOptions.ForceMstvfOneRow == targetOptions.ForceMstvfOneRow
            && NullableDoubleEquals(currentOptions.MstvfRowOverride, targetOptions.MstvfRowOverride))
        {
            return false;
        }

        var compiledRowsDiffer = RowsDifferSignificantly(oldPlan.EstimatedRows, newPlan.EstimatedRows);
        var recostedRowsDiffer = RowsDifferSignificantly(oldRecosted.EstimatedRows, newRecosted.EstimatedRows);
        if (!compiledRowsDiffer && !recostedRowsDiffer)
        {
            return false;
        }

        var hasAnyEmpiricalOverrides =
            empirical.TableRowOverrides is { Count: > 0 }
            || empirical.FilterSelectivityOverrides is { Count: > 0 }
            || empirical.JoinRowOverrides is { Count: > 0 }
            || empirical.AscendingKeyRowOverrides is { Count: > 0 };

        return !hasAnyEmpiricalOverrides || recostedRowsDiffer;
    }

    private static bool RowsDifferSignificantly(double left, double right)
    {
        var min = Math.Max(1.0, Math.Min(left, right));
        var max = Math.Max(1.0, Math.Max(left, right));
        return max / min > 1.05;
    }

    private static PlanMigrationVerdict ClassifyVerdict(bool sameShapeAndMode, bool hasUnbackedCeDivergence, double oldTrue, double newTrue)
    {
        if (sameShapeAndMode)
        {
            return PlanMigrationVerdict.Unchanged;
        }

        if (hasUnbackedCeDivergence)
        {
            return PlanMigrationVerdict.DataDependent;
        }

        if (newTrue > oldTrue * RegressionRatioThreshold && (newTrue - oldTrue) > RegressionAbsoluteCostFloor)
        {
            return PlanMigrationVerdict.Regression;
        }

        if (oldTrue > newTrue * RegressionRatioThreshold && (oldTrue - newTrue) > RegressionAbsoluteCostFloor)
        {
            return PlanMigrationVerdict.Improved;
        }

        return PlanMigrationVerdict.Safe;
    }

    private static IList<OptimizerHint> GetStatementHints(TSqlStatement statement) => statement switch
    {
        SelectStatement sel => sel.OptimizerHints,
        InsertStatement ins => ins.OptimizerHints,
        UpdateStatement upd => upd.OptimizerHints,
        DeleteStatement del => del.OptimizerHints,
        MergeStatement merge => merge.OptimizerHints,
        _ => [],
    };

    private static CardinalityModelOptions ApplyStatementHints(CardinalityModelOptions baseOptions, IList<OptimizerHint> hints, DatabaseCatalog catalog)
    {
        if (hints.Count == 0)
        {
            return baseOptions;
        }

        var opts = baseOptions;
        var traceFlags = StatementHints.QueryTraceOnFlags(hints);

        var env = OptimizerEnvironment.From(catalog).Retarget(
            baseOptions.EffectiveCompatibilityLevel,
            baseOptions.ScopedLegacyCardinalityEstimation ?? baseOptions.IsLegacyCeForcedByEnvironment,
            ignoreStatementPins: false);
        var envModel = env.ForStatement(hints);
        var effectiveLevel = envModel.OptimizerLevel ?? envModel.PreOptimizerLevel ?? baseOptions.EffectiveCompatibilityLevel;
        var effectiveEstimator = envModel.Estimator ?? (effectiveLevel >= 120 ? CardinalityEstimator.New : CardinalityEstimator.Legacy);
        if (effectiveLevel != opts.EffectiveCompatibilityLevel || effectiveEstimator != opts.Estimator)
        {
            opts = SwitchEstimatorPreservingEnvironment(opts, effectiveEstimator, effectiveLevel, catalog);
        }

        if (StatementHints.UsesHint(hints, "ASSUME_FULL_INDEPENDENCE_FOR_FILTER_ESTIMATES")
            || (opts.Estimator == CardinalityEstimator.New && traceFlags.Contains(9472)))
        {
            opts = opts with { FilterStrategy = FilterCombinationStrategy.Independence };
        }
        else if (StatementHints.UsesHint(hints, "ASSUME_MIN_SELECTIVITY_FOR_FILTER_ESTIMATES")
            || (opts.Estimator == CardinalityEstimator.New && traceFlags.Contains(9471))
            || (opts.Estimator == CardinalityEstimator.Legacy && traceFlags.Contains(4137)))
        {
            opts = opts with { FilterStrategy = FilterCombinationStrategy.MinSelectivity };
        }
        else if (StatementHints.UsesHint(hints, "ASSUME_PARTIAL_CORRELATION_FOR_FILTER_ESTIMATES"))
        {
            opts = opts with { FilterStrategy = FilterCombinationStrategy.ExponentialBackoff };
        }

        if (StatementHints.UsesHint(hints, "ENABLE_QUERY_OPTIMIZER_HOTFIXES") || traceFlags.Contains(4199))
        {
            opts = opts with { QueryOptimizerHotfixesEnabled = true };
        }

        if (StatementHints.UsesHint(hints, "ASSUME_JOIN_PREDICATE_DEPENDS_ON_FILTERS") || traceFlags.Contains(9476))
        {
            opts = opts with { AssumeJoinPredicateDependsOnFilters = true };
        }

        if (StatementHints.UsesHint(hints, "DISABLE_DEFERRED_COMPILATION_TV")
            || catalog.IsScopedConfigurationDisabled("DEFERRED_COMPILATION_TV"))
        {
            opts = opts with { DeferredTableVariableCompilation = false };
        }
        else if (StatementHints.UsesHint(hints, "FORCE_DEFERRED_COMPILATION_TV"))
        {
            opts = opts with { DeferredTableVariableCompilation = true };
        }

        if (StatementHints.UsesHint(hints, "DISABLE_INTERLEAVED_EXECUTION_TVF")
            || traceFlags.Contains(11005)
            || StatementHints.UsesHint(hints, "DISABLE_PARAMETER_SNIFFING")
            || traceFlags.Contains(4136))
        {
            opts = opts with { InterleavedExecutionEnabled = false };
        }

        if (traceFlags.Contains(9489))
        {
            opts = opts with { DisableAscendingKeyLogic = true };
        }

        if (traceFlags.Contains(9473))
        {
            opts = opts with { DisableOneRowFloor = true };
        }

        if (opts.Estimator == CardinalityEstimator.New && traceFlags.Contains(10074))
        {
            opts = opts with { AssumeCorrelatedDistinctValues = true };
        }

        if (traceFlags.Contains(9474) || traceFlags.Contains(9478) || traceFlags.Contains(9480))
        {
            opts = opts with { UseFineHistogramJoinAlignment = true };
        }

        if (traceFlags.Contains(9491))
        {
            opts = opts with { DisableRedundantFilterJoinAdjustment = true };
        }

        if (opts.Estimator == CardinalityEstimator.New && traceFlags.Contains(9488))
        {
            opts = opts with { ForceMstvfOneRow = true };
        }

        if (traceFlags.Contains(2386))
        {
            opts = opts with { MstvfRowOverride = 10000.0 };
        }
        else if (opts.Estimator == CardinalityEstimator.Legacy && traceFlags.Contains(2385))
        {
            opts = opts with { MstvfRowOverride = 100.0 };
        }
        else if (traceFlags.Contains(2384))
        {
            opts = opts with { MstvfRowOverride = 3.0 };
        }

        return opts;
    }

    private static CardinalityModelOptions SwitchEstimatorPreservingEnvironment(
        CardinalityModelOptions opts,
        CardinalityEstimator estimator,
        int effectiveCompatibilityLevel,
        DatabaseCatalog catalog)
    {
        var deferredTv = !catalog.IsScopedConfigurationDisabled("DEFERRED_COMPILATION_TV")
            && (opts.DeferredTableVariableCompilation || effectiveCompatibilityLevel >= 150)
            && effectiveCompatibilityLevel >= 150;
        var interleaved = effectiveCompatibilityLevel >= 140
            && !catalog.IsScopedConfigurationDisabled("INTERLEAVED_EXECUTION_TVF")
            && opts.InterleavedExecutionEnabled;

        return estimator == CardinalityEstimator.Legacy
            ? opts with
            {
                Estimator = CardinalityEstimator.Legacy,
                EffectiveCompatibilityLevel = effectiveCompatibilityLevel,
                FilterStrategy = FilterCombinationStrategy.Independence,
                AssumeJoinPredicateDependsOnFilters = true,
                UseFineHistogramJoinAlignment = true,
                DeferredTableVariableCompilation = deferredTv,
                InterleavedExecutionEnabled = interleaved,
            }
            : opts with
            {
                Estimator = CardinalityEstimator.New,
                EffectiveCompatibilityLevel = effectiveCompatibilityLevel,
                FilterStrategy = FilterCombinationStrategy.ExponentialBackoff,
                AssumeJoinPredicateDependsOnFilters = false,
                UseFineHistogramJoinAlignment = false,
                DeferredTableVariableCompilation = deferredTv,
                InterleavedExecutionEnabled = interleaved,
            };
    }

    private static OptimizationResult OptimizeCandidate(
        RelOp normalized,
        ColRefTable colRefs,
        EngineRuleRegistry registry,
        DatabaseCatalog scaledCatalog,
        CardinalityModelOptions opts,
        CostModelContext costCtx,
        IList<OptimizerHint> hints)
    {
        var hintList = hints as IReadOnlyList<OptimizerHint> ?? [.. hints];
        return CascadesEngine.OptimizeRelOp(normalized, colRefs, opts, costCtx, registry, hintList, scaledCatalog);
    }

    private readonly record struct HintSearchEnvironment(EngineRuleRegistry Registry, DatabaseCatalog ScaledCatalog, CostModelContext TargetCostCtx, EmpiricalCardinalityContext Empirical);

    private readonly record struct StatementParallelism(int? StatementMaxDop, bool BatchModeDisabledByHint);

    private readonly record struct HintEstimators(CardinalityModelOptions CurrentOptions, CardinalityModelOptions TargetOptions);

    private static (string? Hint, double? FixedCost) FindBestFixHint(
        RelOp normalized,
        ColRefTable colRefs,
        HintSearchEnvironment environment,
        IList<OptimizerHint> hints,
        StatementParallelism parallelism,
        HintEstimators estimators,
        double oldTrueCost)
    {
        var (registry, scaledCatalog, targetCostCtx, empirical) = environment;
        var (statementMaxDop, batchModeDisabledByHint) = parallelism;
        var (currentOptions, targetOptions) = estimators;

        string? bestHint = null;
        double? bestCost = null;
        var acceptableCeiling = oldTrueCost * 1.10;

        var statementTraceFlags = StatementHints.QueryTraceOnFlags(hints);
        foreach (var (hintName, apply) in CandidateFixHints)
        {
            if (string.Equals(hintName, "FORCE_LEGACY_CARDINALITY_ESTIMATION", StringComparison.Ordinal)
                && statementTraceFlags.Contains(2312))
            {
                continue;
            }

            var candidateOpts = apply(targetOptions);
            var candidateResult = OptimizeCandidate(normalized, colRefs, registry, scaledCatalog, candidateOpts, targetCostCtx, hints);
            if (candidateResult.Plan is null)
            {
                continue;
            }

            var candidateTrue = RecostPlan(candidateResult.Plan, empirical, targetCostCtx).Cost.SubtreeCost;
            if (candidateTrue <= acceptableCeiling && (bestCost is null || candidateTrue < bestCost.Value))
            {
                bestHint = hintName;
                bestCost = candidateTrue;
            }
        }

        if (targetCostCtx.BatchModeEnabled)
        {
            var noBatchCtx = targetCostCtx with { BatchModeEnabled = false };
            var noBatchResult = OptimizeCandidate(normalized, colRefs, registry, scaledCatalog, targetOptions, noBatchCtx, hints);
            if (noBatchResult.Plan is not null)
            {
                var noBatchTrue = RecostPlan(noBatchResult.Plan, empirical, noBatchCtx).Cost.SubtreeCost;
                if (noBatchTrue <= acceptableCeiling && (bestCost is null || noBatchTrue < bestCost.Value))
                {
                    bestHint = "DISALLOW_BATCH_MODE";
                    bestCost = noBatchTrue;
                }
            }
        }

        if (bestHint is not null)
        {
            return (bestHint, bestCost);
        }

        List<OptimizerHint> rowGoalHints =
        [
            .. hints,
            new UseHintList { Hints = { new StringLiteral { Value = "DISABLE_OPTIMIZER_ROWGOAL" } } },
        ];
        var noRowGoalResult = OptimizeCandidate(normalized, colRefs, registry, scaledCatalog, targetOptions, targetCostCtx, rowGoalHints);
        if (noRowGoalResult.Plan is not null)
        {
            var noRowGoalTrue = RecostPlan(noRowGoalResult.Plan, empirical, targetCostCtx).Cost.SubtreeCost;
            if (noRowGoalTrue <= acceptableCeiling)
            {
                return ("DISABLE_OPTIMIZER_ROWGOAL", noRowGoalTrue);
            }
        }

        var curLevel = currentOptions.EffectiveCompatibilityLevel;
        if (SupportedCompatLevels.Contains(curLevel)
            && curLevel < targetOptions.EffectiveCompatibilityLevel
            && scaledCatalog.EnabledGlobalTraceFlags?.Contains(11041) != true)
        {
            var compatEnv = OptimizerEnvironment.From(scaledCatalog).Retarget(
                curLevel,
                targetOptions.ScopedLegacyCardinalityEstimation ?? targetOptions.IsLegacyCeForcedByEnvironment,
                ignoreStatementPins: false);
            var compatEst = compatEnv.ForStatement(hints).Estimator
                ?? (curLevel < 120 ? CardinalityEstimator.Legacy : targetOptions.Estimator);
            var compatOpts = SwitchEstimatorPreservingEnvironment(targetOptions, compatEst, curLevel, scaledCatalog);
            var compatCostCtx = CostModelContext.From(scaledCatalog, statementMaxDop, curLevel, batchModeDisabledByHint);
            var compatResult = OptimizeCandidate(normalized, colRefs, registry, scaledCatalog, compatOpts, compatCostCtx, hints);
            if (compatResult.Plan is not null)
            {
                var compatTrue = RecostPlan(compatResult.Plan, empirical, targetCostCtx).Cost.SubtreeCost;
                if (compatTrue <= acceptableCeiling)
                {
                    return ($"QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_{curLevel}", compatTrue);
                }
            }
        }

        return (null, null);
    }

    private static string BuildSummary(
        PlanMigrationVerdict verdict,
        string oldSig,
        string newSig,
        double oldTrue,
        double newTrue,
        string? fixHint,
        double? fixedCost)
    {
        return verdict switch
        {
            PlanMigrationVerdict.Regression when fixHint is not null
                => $"Plan regression ({oldSig} cost {oldTrue:F4} -> {newSig} cost {newTrue:F4}); verified fix: OPTION (USE HINT('{fixHint}')) restores cost {fixedCost:F4}.",
            PlanMigrationVerdict.Regression
                => $"Plan regression ({oldSig} cost {oldTrue:F4} -> {newSig} cost {newTrue:F4}).",
            PlanMigrationVerdict.Improved
                => $"Plan improved ({oldSig} cost {oldTrue:F4} -> {newSig} cost {newTrue:F4}).",
            PlanMigrationVerdict.DataDependent
                => $"Plan shape changes ({oldSig} -> {newSig}); impact is data-dependent because CE row estimates differ without empirical row-count data.",
            PlanMigrationVerdict.Safe
                => $"Plan changed safely ({oldSig} -> {newSig}, cost {oldTrue:F4} -> {newTrue:F4}).",
            _ => $"Plan unchanged ({oldSig}, cost {newTrue:F4}).",
        };
    }

    public static IReadOnlyList<PlanMigrationAssessment> AnalyzeScripts(
        IReadOnlyList<SqlParseResult> parseResults,
        DatabaseCatalog catalog,
        CardinalityModelOptions currentOptions,
        CardinalityModelOptions targetOptions,
        EmpiricalCardinalityContext? empirical = null,
        IReadOnlyList<double>? scaleFactors = null) =>
        AnalyzeScriptsWithCoverage(parseResults, catalog, currentOptions, targetOptions, empirical, scaleFactors).Assessments;

    public static PlanMigrationBatchResult AnalyzeScriptsWithCoverage(
        IReadOnlyList<SqlParseResult> parseResults,
        DatabaseCatalog catalog,
        CardinalityModelOptions currentOptions,
        CardinalityModelOptions targetOptions,
        EmpiricalCardinalityContext? empirical = null,
        IReadOnlyList<double>? scaleFactors = null,
        IReadOnlyList<ParsedDynamicSqlUnit>? dynamicSqlUnits = null)
    {
        ArgumentNullException.ThrowIfNull(parseResults);
        ArgumentNullException.ThrowIfNull(catalog);

        var effectiveScales = scaleFactors is { Count: > 0 } ? scaleFactors : [1.0];
        var baseEmpirical = empirical ?? EmpiricalCardinalityContext.Empty;
        var preparedScales = effectiveScales
            .Select(scale => (
                Scale: scale,
                Catalog: Math.Abs(scale - 1.0) > 1e-9 ? CatalogStatisticsScaler.ScaleCatalog(catalog, scale) : catalog,
                Empirical: ScaleEmpirical(baseEmpirical, scale)))
            .ToList();
        var results = new List<PlanMigrationAssessment>();
        var totalStatements = 0;
        var modeledStatements = 0;
        var unmodeledStatements = 0;
        var reasonCounts = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var parseResult in parseResults)
        {
            if (parseResult.Fragment is not TSqlFragment fragment)
            {
                continue;
            }

            var collector = new SelectStatementCollector();
            fragment.Accept(collector);
            foreach (var (stmt, moduleName) in collector.Statements)
            {
                totalStatements++;
                var (assessment, wasUnmodeled, reason) = AnalyzeAcrossScales(
                    stmt, moduleName, parseResult.SourcePath, currentOptions, targetOptions, preparedScales);
                if (wasUnmodeled)
                {
                    unmodeledStatements++;
                    var key = reason ?? "Unmodeled query shape.";
                    reasonCounts[key] = reasonCounts.GetValueOrDefault(key) + 1;
                }
                else
                {
                    modeledStatements++;
                    if (assessment is not null)
                    {
                        results.Add(assessment);
                    }
                }
            }
        }

        if (dynamicSqlUnits is { Count: > 0 })
        {
            var seenLocations = new HashSet<(string SourcePath, int Line, int Column)>();
            foreach (var unit in dynamicSqlUnits)
            {
                if (unit.ParseResult.Fragment is not TSqlFragment fragment)
                {
                    continue;
                }

                var unitScales = ReferenceEquals(unit.Catalog, catalog)
                    ? preparedScales
                    : effectiveScales
                        .Select(scale => (
                            Scale: scale,
                            Catalog: Math.Abs(scale - 1.0) > 1e-9 ? CatalogStatisticsScaler.ScaleCatalog(unit.Catalog, scale) : unit.Catalog,
                            Empirical: ScaleEmpirical(baseEmpirical, scale)))
                        .ToList();

                var collector = new SelectStatementCollector();
                fragment.Accept(collector);
                foreach (var (stmt, moduleName) in collector.Statements)
                {
                    var mapped = unit.MapSpan(stmt.StartLine, stmt.StartColumn);
                    if (!seenLocations.Add((mapped.SourcePath, mapped.Line, mapped.Column)))
                    {
                        continue;
                    }

                    totalStatements++;
                    var (assessment, wasUnmodeled, reason) = AnalyzeAcrossScales(
                        stmt, moduleName ?? unit.ModuleName, unit.ParseResult.SourcePath, currentOptions, targetOptions, unitScales);
                    if (wasUnmodeled)
                    {
                        unmodeledStatements++;
                        var key = reason ?? "Unmodeled query shape.";
                        reasonCounts[key] = reasonCounts.GetValueOrDefault(key) + 1;
                    }
                    else
                    {
                        modeledStatements++;
                        if (assessment is not null)
                        {
                            results.Add(assessment with
                            {
                                SourcePath = mapped.SourcePath,
                                Line = mapped.Line,
                                Column = mapped.Column,
                            });
                        }
                    }
                }
            }
        }

        var orderedReasons = reasonCounts
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => kv.Key, StringComparer.Ordinal)
            .Select(kv => new UnmodeledReasonCount(kv.Key, kv.Value))
            .ToList();

        var coverage = new PlanMigrationCoverageSummary(totalStatements, modeledStatements, unmodeledStatements, orderedReasons);
        return new PlanMigrationBatchResult(results, coverage);
    }

    private static (PlanMigrationAssessment? Assessment, bool WasUnmodeled, string? UnmodeledReason) AnalyzeAcrossScales(
        TSqlStatement stmt,
        string? moduleName,
        string sourcePath,
        CardinalityModelOptions currentOptions,
        CardinalityModelOptions targetOptions,
        IReadOnlyList<(double Scale, DatabaseCatalog Catalog, EmpiricalCardinalityContext Empirical)> preparedScales)
    {
        PlanMigrationAssessment? improvedOrDataDependent = null;
        foreach (var (scale, scaledCatalog, scaledEmpirical) in preparedScales)
        {
            var assessment = AnalyzePreparedStatement(
                stmt,
                scaledCatalog,
                scaledEmpirical,
                sourcePath,
                new BaseEstimators(currentOptions, targetOptions),
                scale,
                moduleName);

            if (assessment.Verdict == PlanMigrationVerdict.Unmodeled)
            {
                return (null, true, assessment.Summary);
            }

            if (assessment.Verdict == PlanMigrationVerdict.Regression)
            {
                return (assessment, false, null);
            }

            if (improvedOrDataDependent is null && assessment.Verdict is PlanMigrationVerdict.Improved or PlanMigrationVerdict.DataDependent)
            {
                improvedOrDataDependent = assessment;
            }
        }

        return (improvedOrDataDependent, false, null);
    }

    private sealed class SelectStatementCollector : ModuleScopedVisitor
    {
        public List<(TSqlStatement Statement, string? ModuleName)> Statements { get; } = [];

        public override void ExplicitVisit(SelectStatement node)
        {
            if (node.QueryExpression is QuerySpecification { FromClause: null })
            {
                return;
            }

            Statements.Add((node, CurrentModuleName));
        }

        public override void ExplicitVisit(InsertStatement node)
        {
            if (node.InsertSpecification?.InsertSource is SelectInsertSource)
            {
                Statements.Add((node, CurrentModuleName));
            }
        }

        public override void ExplicitVisit(UpdateStatement node) => Statements.Add((node, CurrentModuleName));

        public override void ExplicitVisit(DeleteStatement node) => Statements.Add((node, CurrentModuleName));

        public override void ExplicitVisit(MergeStatement node) => Statements.Add((node, CurrentModuleName));
    }

    private static bool NullableDoubleEquals(double? left, double? right) =>
        (left is null && right is null)
        || (left is { } l && right is { } r && Math.Abs(l - r) < 1e-9);
}
