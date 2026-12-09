using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Parsing;

namespace SilentScan.Core.Optimizer.Migration;

public enum PlanMigrationVerdict
{
    Unmodeled,
    Unchanged,
    Safe,
    Improved,
    Regression,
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

    private static readonly (string HintName, Func<CardinalityModelOptions, CardinalityModelOptions> Apply)[] CandidateFixHints =
    [
        ("ASSUME_FULL_INDEPENDENCE_FOR_FILTER_ESTIMATES", o => o with { FilterStrategy = FilterCombinationStrategy.Independence }),
        ("ASSUME_MIN_SELECTIVITY_FOR_FILTER_ESTIMATES", o => o with { FilterStrategy = FilterCombinationStrategy.MinSelectivity }),
        ("ASSUME_JOIN_PREDICATE_DEPENDS_ON_FILTERS", o => o with { AssumeJoinPredicateDependsOnFilters = true }),
        ("FORCE_LEGACY_CARDINALITY_ESTIMATION", o => CardinalityModelOptions.Legacy(o.EffectiveCompatibilityLevel)),
    ];

    public static PhysicalPlanNode RecostPlan(
        PhysicalPlanNode plan,
        EmpiricalCardinalityContext empirical,
        CostModelContext ctx)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(empirical);
        ArgumentNullException.ThrowIfNull(ctx);

        var recostedChildren = plan.Children.Select(c => RecostPlan(c, empirical, ctx)).ToList();
        var (empRows, newCost) = RecostNode(plan, recostedChildren, empirical, ctx);

        return plan with
        {
            EstimatedRows = empRows,
            Cost = newCost,
            Children = recostedChildren,
        };
    }

    private static (double Rows, OperatorCost Cost) RecostNode(
        PhysicalPlanNode plan,
        List<PhysicalPlanNode> children,
        EmpiricalCardinalityContext empirical,
        CostModelContext ctx)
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
                => RecostScanOrSeek(plan, baseRows, isSeek: false, empirical, effectiveCtx),
            PhysicalOperatorKind.ClusteredIndexSeek or PhysicalOperatorKind.IndexSeek
                => RecostScanOrSeek(plan, baseRows, isSeek: true, empirical, effectiveCtx),
            PhysicalOperatorKind.KeyLookup => RecostKeyLookup(plan, baseRows, empirical, effectiveCtx),
            PhysicalOperatorKind.Filter => RecostFilter(plan, children[0], empirical, effectiveCtx),
            PhysicalOperatorKind.NestedLoopsJoin => RecostNestedLoops(plan, children, empirical, effectiveCtx),
            PhysicalOperatorKind.HashJoin => RecostHashJoin(plan, children, empirical, effectiveCtx),
            PhysicalOperatorKind.MergeJoin => RecostMergeJoin(plan, children, empirical, effectiveCtx),
            PhysicalOperatorKind.Sort => RecostSort(plan, children[0], effectiveCtx),
            PhysicalOperatorKind.StreamAggregate => RecostStreamAgg(plan, children[0], effectiveCtx),
            PhysicalOperatorKind.HashAggregate => RecostHashAgg(plan, children[0], effectiveCtx),
            PhysicalOperatorKind.Top => (Math.Min(plan.EstimatedRows, children[0].EstimatedRows), OperatorCostModel.CostTop(children[0].Cost, Math.Min(plan.EstimatedRows, children[0].EstimatedRows), meta.Offset ?? 0L, effectiveCtx)),
            PhysicalOperatorKind.Concatenation => RecostConcatenation(children, effectiveCtx),
            PhysicalOperatorKind.ParallelExchange => (children[0].EstimatedRows, OperatorCostModel.CostExchange(children[0].Cost, children[0].EstimatedRows, children[0].AverageRowBytes, 4, ctx.EffectiveDop)),
            _ => (plan.EstimatedRows, plan.Cost),
        };
    }

    private static (double Rows, OperatorCost Cost) RecostScanOrSeek(
        PhysicalPlanNode plan,
        double baseRows,
        bool isSeek,
        EmpiricalCardinalityContext empirical,
        CostModelContext ctx)
    {
        var meta = plan.Details;
        var totalPages = Math.Max(1.0, meta.Index?.PageCount ?? meta.Table?.DataPageCount ?? Math.Ceiling(baseRows / 20.0));
        var rowsRead = isSeek ? Math.Min(baseRows, ResolveEmpiricalFilteredRows(meta.Table, meta.Predicate, plan.EstimatedRows, baseRows, empirical)) : baseRows;
        var cost = OperatorCostModel.CostRangeScanOrSeek(rowsRead, baseRows, totalPages, isSeek, ctx);
        return (rowsRead, cost);
    }

    private static (double Rows, OperatorCost Cost) RecostKeyLookup(
        PhysicalPlanNode plan,
        double baseRows,
        EmpiricalCardinalityContext empirical,
        CostModelContext ctx)
    {
        var meta = plan.Details;
        var totalPages = Math.Max(1.0, meta.Table?.DataPageCount ?? Math.Ceiling(baseRows / 20.0));
        var rows = ResolveEmpiricalFilteredRows(meta.Table, meta.Predicate, plan.EstimatedRows, baseRows, empirical);
        var cost = OperatorCostModel.CostKeyOrRidLookup(rows, totalPages, isOrdered: false, ctx);
        return (rows, cost);
    }

    private static (double Rows, OperatorCost Cost) RecostFilter(
        PhysicalPlanNode plan,
        PhysicalPlanNode child,
        EmpiricalCardinalityContext empirical,
        CostModelContext ctx)
    {
        var meta = plan.Details;
        var outRows = ResolveEmpiricalFilteredRows(meta.Table, meta.Predicate, plan.EstimatedRows, child.EstimatedRows, empirical);
        var cost = OperatorCostModel.CostFilter(child.Cost, child.EstimatedRows, ctx);
        return (outRows, cost);
    }

    private static (double Rows, OperatorCost Cost) RecostConcatenation(
        List<PhysicalPlanNode> children,
        CostModelContext ctx)
    {
        var totalRows = children.Sum(c => c.EstimatedRows);
        var dop = Math.Max(1, ctx.EffectiveDop);
        var cpu = (Math.Max(1.0, totalRows) * CostConstants.TopCpuPerRow) / dop;
        var subtree = children.Sum(c => c.Cost.SubtreeCost) + cpu;
        var maxGrant = children.Max(c => c.Cost.MemoryGrantKb);
        var spill = children.Sum(c => c.Cost.SpillIoCost);
        return (totalRows, new OperatorCost(0.0, cpu, subtree, maxGrant, spill));
    }

    private static (double Rows, OperatorCost Cost) RecostNestedLoops(
        PhysicalPlanNode plan,
        List<PhysicalPlanNode> children,
        EmpiricalCardinalityContext empirical,
        CostModelContext ctx)
    {
        var outer = children[0];
        var inner = children[1];
        if (inner.Kind == PhysicalOperatorKind.KeyLookup)
        {
            var lookupCost = OperatorCostModel.CostKeyOrRidLookup(
                outer.EstimatedRows,
                Math.Max(1.0, inner.Details.Table?.DataPageCount ?? 100.0),
                isOrdered: false,
                ctx);
            var nlLocal = OperatorCostModel.CostNestedLoopsJoin(
                new JoinChildInput(outer.Cost, outer.EstimatedRows, outer.AverageRowBytes),
                OperatorCost.Zero,
                ctx);
            var combined = new OperatorCost(
                outer.Cost.IoCost + lookupCost.IoCost,
                outer.Cost.CpuCost + lookupCost.CpuCost + nlLocal.LocalCost,
                outer.Cost.SubtreeCost + lookupCost.SubtreeCost + nlLocal.LocalCost);
            return (outer.EstimatedRows, combined);
        }

        var outRows = ResolveEmpiricalJoinRows(plan, outer, inner, outer.EstimatedRows, inner.EstimatedRows, empirical);
        var nlCost = OperatorCostModel.CostNestedLoopsJoin(
            new JoinChildInput(outer.Cost, outer.EstimatedRows, outer.AverageRowBytes),
            inner.Cost,
            ctx,
            new NestedLoopsOptions(
                InnerRebindIoFactor: 0.5,
                InnerRewindIoFactor: 0.0,
                IsCorrelated: (plan.Details.JoinPredicates?.Count ?? 0) > 0,
                DistinctOuterKeys: Math.Max(1.0, outer.EstimatedRows * 0.5)));
        return (outRows, nlCost);
    }

    private static (double Rows, OperatorCost Cost) RecostHashJoin(
        PhysicalPlanNode plan,
        List<PhysicalPlanNode> children,
        EmpiricalCardinalityContext empirical,
        CostModelContext ctx)
    {
        var build = children[0];
        var probe = children[1];
        var outRows = ResolveEmpiricalJoinRows(plan, build, probe, build.EstimatedRows, probe.EstimatedRows, empirical);
        var grantKb = plan.Details.CompiledMemoryGrantKb > 0 ? plan.Details.CompiledMemoryGrantKb : (double?)null;
        var cost = OperatorCostModel.CostHashJoin(
            new JoinChildInput(build.Cost, build.EstimatedRows, build.AverageRowBytes),
            new JoinChildInput(probe.Cost, probe.EstimatedRows, probe.AverageRowBytes),
            outRows,
            ctx,
            new HashJoinOptions(plan.Details.KeyColumnCount, plan.Details.JoinKind == JoinKind.FullOuter, grantKb));
        return (outRows, cost);
    }

    private static (double Rows, OperatorCost Cost) RecostMergeJoin(
        PhysicalPlanNode plan,
        List<PhysicalPlanNode> children,
        EmpiricalCardinalityContext empirical,
        CostModelContext ctx)
    {
        var left = children[0];
        var right = children[1];
        var outRows = ResolveEmpiricalJoinRows(plan, left, right, left.EstimatedRows, right.EstimatedRows, empirical);
        var cost = OperatorCostModel.CostMergeJoin(
            new JoinChildInput(left.Cost, left.EstimatedRows, left.AverageRowBytes),
            new JoinChildInput(right.Cost, right.EstimatedRows, right.AverageRowBytes),
            outRows,
            ctx,
            new MergeJoinOptions(plan.Details.IsManyToMany, Math.Max(1.0, Math.Min(left.EstimatedRows, right.EstimatedRows)), plan.Details.JoinKind == JoinKind.FullOuter));
        return (outRows, cost);
    }

    private static (double Rows, OperatorCost Cost) RecostSort(
        PhysicalPlanNode plan,
        PhysicalPlanNode child,
        CostModelContext ctx)
    {
        var grantKb = plan.Details.CompiledMemoryGrantKb > 0 ? plan.Details.CompiledMemoryGrantKb : (double?)null;
        var cost = OperatorCostModel.CostSort(
            child.Cost,
            child.EstimatedRows,
            plan.AverageRowBytes,
            ctx,
            new SortOptions(plan.Details.IsTopNSort, plan.Details.TopN, grantKb));
        return (child.EstimatedRows, cost);
    }

    private static (double Rows, OperatorCost Cost) RecostStreamAgg(
        PhysicalPlanNode plan,
        PhysicalPlanNode child,
        CostModelContext ctx)
    {
        var groups = (plan.Details.GroupByColumns?.Count ?? 0) == 0 ? 1.0 : Math.Min(plan.EstimatedRows, child.EstimatedRows);
        var cost = OperatorCostModel.CostStreamAggregate(child.Cost, child.EstimatedRows, groups, plan.Details.HasAggregateExpressions, ctx);
        return (groups, cost);
    }

    private static (double Rows, OperatorCost Cost) RecostHashAgg(
        PhysicalPlanNode plan,
        PhysicalPlanNode child,
        CostModelContext ctx)
    {
        var groups = Math.Min(plan.EstimatedRows, child.EstimatedRows);
        var grantKb = plan.Details.CompiledMemoryGrantKb > 0 ? plan.Details.CompiledMemoryGrantKb : (double?)null;
        var cost = OperatorCostModel.CostHashAggregate(
            child.Cost,
            child.EstimatedRows,
            groups,
            ctx,
            new HashAggregateOptions(plan.AverageRowBytes, plan.Details.KeyColumnCount, plan.Details.HasAggregateExpressions, grantKb));
        return (groups, cost);
    }

    private static double ResolveEmpiricalFilteredRows(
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

        var cols = andPred.Children
            .OfType<ColumnComparisonPredicate>()
            .Where(c => c.Operator == ComparisonOperator.Equal)
            .Select(c => c.ColumnName)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (cols.Count < 2)
        {
            return null;
        }

        var key = EmpiricalCardinalityContext.FilterKey(table.QualifiedName, cols);
        return empirical.FilterSelectivityOverrides.TryGetValue(key, out var multiSel)
            ? Math.Max(1.0, baseRows * CardinalityConstants.ClampSelectivity(multiSel))
            : null;
    }

    private static double? TryResolveAscendingKeyRows(
        CatalogTable table,
        IFilterPredicate? predicate,
        EmpiricalCardinalityContext empirical)
    {
        if (predicate is not ColumnComparisonPredicate { IsUnknownVariable: false, ConstantValue: not null } cmp
            || cmp.Operator == ComparisonOperator.NotEqual
            || empirical.AscendingKeyRowOverrides is null)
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
        return maxKey is not null && HistogramEvaluator.CompareKeys(cmp.ConstantValue, maxKey) > 0
            ? Math.Max(1.0, ascRows)
            : null;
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
            && plan.Details.JoinPredicates is { Count: > 0 } preds)
        {
            var leftTable = UnwrapTable(left);
            var rightTable = UnwrapTable(right);
            var eq = preds.FirstOrDefault(p => p.Operator == ComparisonOperator.Equal);
            if (leftTable is not null && rightTable is not null && eq is not null)
            {
                var key = EmpiricalCardinalityContext.JoinKey(
                    leftTable.QualifiedName,
                    eq.LeftColumnName,
                    rightTable.QualifiedName,
                    eq.RightColumnName);
                if (empirical.JoinRowOverrides.TryGetValue(key, out var joinOverride))
                {
                    return Math.Max(1.0, joinOverride);
                }
            }
        }

        if (plan.EstimatedRows > 0 && leftRows > 0 && rightRows > 0)
        {
            return plan.EstimatedRows;
        }

        return Math.Max(1.0, Math.Max(leftRows, rightRows));
    }

    private static CatalogTable? UnwrapTable(PhysicalPlanNode node)
    {
        if (node.Details.Table is { } table)
        {
            return table;
        }

        foreach (var child in node.Children)
        {
            if (UnwrapTable(child) is { } found)
            {
                return found;
            }
        }

        return null;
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
        var costCtx = CostModelContext.From(scaledCatalog);
        var empirical = ScaleEmpirical(request.Empirical ?? EmpiricalCardinalityContext.Empty, request.ScaleFactor);
        var hints = statement is SelectStatement sel ? sel.OptimizerHints : [];

        var logicalTree = QueryToLogicalTreeBuilder.BuildFromStatement(statement, scaledCatalog);
        var oldResult = CascadesOptimizer.OptimizeLogical(logicalTree, request.CurrentOptions, costCtx, hints);
        var newResult = CascadesOptimizer.OptimizeLogical(logicalTree, request.TargetOptions, costCtx, hints);

        if (oldResult.IsUnmodeled || newResult.IsUnmodeled || oldResult.Plan is null || newResult.Plan is null)
        {
            return new PlanMigrationAssessment(
                request.SourcePath,
                statement.StartLine,
                statement.StartColumn,
                PlanMigrationVerdict.Unmodeled,
                string.Empty,
                string.Empty,
                0.0,
                0.0,
                request.ScaleFactor,
                null,
                null,
                oldResult.UnmodeledReason ?? newResult.UnmodeledReason ?? "Unmodeled query shape.");
        }

        var oldSig = oldResult.Plan.Signature();
        var newSig = newResult.Plan.Signature();
        var oldTrue = RecostPlan(oldResult.Plan, empirical, costCtx).Cost.SubtreeCost;
        var newTrue = RecostPlan(newResult.Plan, empirical, costCtx).Cost.SubtreeCost;

        var verdict = ClassifyVerdict(oldSig, newSig, oldTrue, newTrue);
        string? recommendedHint = null;
        double? fixedCost = null;

        if (verdict == PlanMigrationVerdict.Regression)
        {
            (recommendedHint, fixedCost) = FindBestFixHint(logicalTree, hints, request.CurrentOptions, request.TargetOptions, costCtx, empirical, oldTrue);
        }

        var summary = BuildSummary(verdict, oldSig, newSig, oldTrue, newTrue, recommendedHint, fixedCost);
        return new PlanMigrationAssessment(
            request.SourcePath,
            statement.StartLine,
            statement.StartColumn,
            verdict,
            oldSig,
            newSig,
            oldTrue,
            newTrue,
            request.ScaleFactor,
            recommendedHint,
            fixedCost,
            summary);
    }

    private static PlanMigrationVerdict ClassifyVerdict(string oldSig, string newSig, double oldTrue, double newTrue)
    {
        if (newTrue > oldTrue * RegressionRatioThreshold && (newTrue - oldTrue) > RegressionAbsoluteCostFloor)
        {
            return PlanMigrationVerdict.Regression;
        }

        if (oldTrue > newTrue * RegressionRatioThreshold && (oldTrue - newTrue) > RegressionAbsoluteCostFloor)
        {
            return PlanMigrationVerdict.Improved;
        }

        return string.Equals(oldSig, newSig, StringComparison.Ordinal)
            ? PlanMigrationVerdict.Unchanged
            : PlanMigrationVerdict.Safe;
    }

    private static (string? Hint, double? FixedCost) FindBestFixHint(
        ILogicalOp logicalTree,
        IList<OptimizerHint> hints,
        CardinalityModelOptions currentOptions,
        CardinalityModelOptions targetOptions,
        CostModelContext costCtx,
        EmpiricalCardinalityContext empirical,
        double oldTrueCost)
    {
        foreach (var (hintName, apply) in CandidateFixHints)
        {
            var candidateOpts = apply(targetOptions);
            var candidateResult = CascadesOptimizer.OptimizeLogical(logicalTree, candidateOpts, costCtx, hints);
            if (candidateResult.Plan is null)
            {
                continue;
            }

            var candidateTrue = RecostPlan(candidateResult.Plan, empirical, costCtx).Cost.SubtreeCost;
            if (candidateTrue <= oldTrueCost * 1.10)
            {
                return (hintName, candidateTrue);
            }
        }

        var curLevel = currentOptions.EffectiveCompatibilityLevel;
        if (SupportedCompatLevels.Contains(curLevel) && curLevel < targetOptions.EffectiveCompatibilityLevel)
        {
            var compatOpts = curLevel < 120
                ? CardinalityModelOptions.Legacy(curLevel)
                : targetOptions with { EffectiveCompatibilityLevel = curLevel };
            var compatResult = CascadesOptimizer.OptimizeLogical(logicalTree, compatOpts, costCtx, hints);
            if (compatResult.Plan is not null)
            {
                var compatTrue = RecostPlan(compatResult.Plan, empirical, costCtx).Cost.SubtreeCost;
                if (compatTrue <= oldTrueCost * 1.10)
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
        IReadOnlyList<double>? scaleFactors = null)
    {
        ArgumentNullException.ThrowIfNull(parseResults);
        ArgumentNullException.ThrowIfNull(catalog);

        var effectiveScales = scaleFactors is { Count: > 0 } ? scaleFactors : [1.0];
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
            foreach (var stmt in collector.Statements)
            {
                totalStatements++;
                var (assessment, wasUnmodeled, reason) = AnalyzeAcrossScales(
                    stmt, parseResult.SourcePath, catalog, currentOptions, targetOptions, empirical, effectiveScales);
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
        string sourcePath,
        DatabaseCatalog catalog,
        CardinalityModelOptions currentOptions,
        CardinalityModelOptions targetOptions,
        EmpiricalCardinalityContext? empirical,
        IReadOnlyList<double> scaleFactors)
    {
        PlanMigrationAssessment? improved = null;
        foreach (var scale in scaleFactors)
        {
            var assessment = AnalyzeStatement(
                stmt,
                catalog,
                new PlanRegressionRequest(sourcePath, currentOptions, targetOptions, empirical, scale));

            if (assessment.Verdict == PlanMigrationVerdict.Unmodeled)
            {
                return (null, true, assessment.Summary);
            }

            if (assessment.Verdict == PlanMigrationVerdict.Regression)
            {
                return (assessment, false, null);
            }

            if (improved is null && assessment.Verdict == PlanMigrationVerdict.Improved)
            {
                improved = assessment;
            }
        }

        return (improved, false, null);
    }

    private sealed class SelectStatementCollector : TSqlFragmentVisitor
    {
        public List<TSqlStatement> Statements { get; } = [];

        public override void ExplicitVisit(SelectStatement node)
        {
            if (node.QueryExpression is QuerySpecification { FromClause: null })
            {
                return;
            }

            Statements.Add(node);
        }

        public override void ExplicitVisit(InsertStatement node)
        {
            if (node.InsertSpecification?.InsertSource is SelectInsertSource)
            {
                Statements.Add(node);
            }
        }

        public override void ExplicitVisit(UpdateStatement node) => Statements.Add(node);

        public override void ExplicitVisit(DeleteStatement node) => Statements.Add(node);
    }
}
