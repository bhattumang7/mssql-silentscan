using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine.Costing;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Optimizer.Migration;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;

namespace SilentScan.Core.Optimizer.Engine.Migration;

public sealed record StatementUpgradeProfile(
    int StatementIndex,
    int Line,
    int Column,
    OptimizationStage Stage,
    double EstimatedRows,
    double SubtreeCost,
    double CompiledMemoryGrantKb,
    EngineNonParallelReason NonParallelReason,
    PlanMigrationAssessment? MigrationAssessment,
    IReadOnlyList<EngineDiagnosticFinding> Diagnostics);

public sealed record ModuleUpgradeScanResult(
    string SourcePath,
    int CurrentCompatibilityLevel,
    int TargetCompatibilityLevel,
    IReadOnlyList<StatementUpgradeProfile> Statements,
    int PerformanceFindingCount,
    int PrecisionFindingCount,
    int CompatibilityRegressionCount,
    string SummaryText);

public static class ModuleUpgradeScanner
{
    public static ModuleUpgradeScanResult ScanScript(
        string sourcePath,
        string sqlText,
        DatabaseCatalog catalog,
        int targetCompatibilityLevel,
        bool? targetLegacyCe = null,
        EmpiricalCardinalityContext? empirical = null,
        EngineRuleRegistry? registry = null)
    {
        ArgumentNullException.ThrowIfNull(sourcePath);
        ArgumentNullException.ThrowIfNull(sqlText);
        ArgumentNullException.ThrowIfNull(catalog);

        var parsed = SqlScriptParser.ParseText(sourcePath, sqlText, initialQuotedIdentifiers: true, compatibilityLevel: catalog.CompatibilityLevel);
        if (parsed.HasErrors || parsed.Fragment is not TSqlScript script)
        {
            return new ModuleUpgradeScanResult(
                sourcePath,
                catalog.CompatibilityLevel ?? 160,
                targetCompatibilityLevel,
                [],
                0,
                0,
                0,
                "Failed to parse T-SQL script.");
        }

        return ScanFragment(sourcePath, script, catalog, targetCompatibilityLevel, targetLegacyCe, empirical, registry);
    }

    public static ModuleUpgradeScanResult ScanFragment(
        string sourcePath,
        TSqlScript script,
        DatabaseCatalog catalog,
        int targetCompatibilityLevel,
        bool? targetLegacyCe = null,
        EmpiricalCardinalityContext? empirical = null,
        EngineRuleRegistry? registry = null)
    {
        ArgumentNullException.ThrowIfNull(sourcePath);
        ArgumentNullException.ThrowIfNull(script);
        ArgumentNullException.ThrowIfNull(catalog);

        var collector = new SelectStatementCollector();
        script.Accept(collector);

        var currentLevel = catalog.CompatibilityLevel ?? 160;
        var currentOptions = CardinalityModelOptions.From(catalog);
        var targetScopedLegacy = targetLegacyCe ?? catalog.LegacyCardinalityEstimationEnabled ?? (targetCompatibilityLevel < 120);
        var targetEnv = OptimizerEnvironment.From(catalog).Retarget(
            targetCompatibilityLevel,
            targetScopedLegacy,
            ignoreStatementPins: false);
        var targetCatalog = catalog.WithOptimizerEnvironment(targetEnv);
        var targetOptions = CardinalityModelOptions.From(targetCatalog);
        var baseCostCtx = CostModelContext.From(catalog);
        var activeRegistry = registry ?? EngineRuleRegistry.CreateDefault();

        var profiles = new List<StatementUpgradeProfile>(collector.Statements.Count);
        var perfCount = 0;
        var precisionCount = 0;
        var regressionCount = 0;

        for (var i = 0; i < collector.Statements.Count; i++)
        {
            var (stmt, moduleName) = collector.Statements[i];
            var bound = SqlAlgebrizer.Bind(stmt, catalog, moduleName);
            var matched = ComputedColumnMatching.Apply(bound, stmt, catalog, moduleName);
            var normalized = QueryNormalizer.Normalize(matched, bound.ColRefs, catalog, hints: bound.QueryHints);

            var nonParallel = normalized is RelUnmodeled
                ? EngineNonParallelReason.None
                : EngineCostingPipeline.EvaluateParallelEligibility(normalized, catalog, baseCostCtx, bound.QueryHints);

            var effCostCtx = nonParallel != EngineNonParallelReason.None
                ? baseCostCtx with { EffectiveDop = 1 }
                : baseCostCtx;

            var opt = CascadesEngine.OptimizeRelOp(
                normalized, bound.ColRefs, currentOptions, effCostCtx, activeRegistry, bound.QueryHints, catalog, bound.Target);

            var diagnostics = new List<EngineDiagnosticFinding>(
                EngineDiagnosticsScanner.AnalyzeStatement(stmt, catalog, targetCompatibilityLevel, moduleName));

            if (opt.Plan is not null)
            {
                InspectPhysicalPlanForPerformance(opt.Plan, diagnostics);
            }

            if (nonParallel == EngineNonParallelReason.NonInlineableScalarUdf)
            {
                diagnostics.Add(new EngineDiagnosticFinding(
                    EngineDiagnosticCategory.Performance,
                    "forced-serial-non-inlineable-udf",
                    "Statement is forced serial because it invokes a non-inlineable scalar UDF."));
            }

            var migration = EngineMigrationEvaluator.EvaluateStatement(
                stmt,
                catalog,
                sourcePath,
                new EstimatorOptionsPair(currentOptions, targetOptions),
                empirical,
                1.0,
                activeRegistry);

            if (migration.Verdict == PlanMigrationVerdict.Regression)
            {
                regressionCount++;
            }

            perfCount += diagnostics.Count(d => d.Category == EngineDiagnosticCategory.Performance);
            precisionCount += diagnostics.Count(d => d.Category == EngineDiagnosticCategory.PrecisionAndDataLoss);

            var summary = opt.Plan is not null
                ? EngineCostingPipeline.ComputeResourceSummary(opt.Plan, effCostCtx, nonParallel)
                : new PlanResourceSummary(0.0, 0.0, 0.0, 0.0, 0.0, false, nonParallel);

            profiles.Add(new StatementUpgradeProfile(
                i,
                stmt.StartLine,
                stmt.StartColumn,
                opt.CompletedStage,
                opt.Plan?.EstimatedRows ?? 0.0,
                summary.TotalSubtreeCost,
                summary.CompiledMemoryGrantKb,
                summary.NonParallelReason,
                migration,
                diagnostics));
        }

        var summaryText = $"{sourcePath}: {profiles.Count} statements, {perfCount} performance findings, {precisionCount} precision findings, {regressionCount} upgrade regressions (compat {currentLevel} -> {targetCompatibilityLevel}).";
        return new ModuleUpgradeScanResult(
            sourcePath,
            currentLevel,
            targetCompatibilityLevel,
            profiles,
            perfCount,
            precisionCount,
            regressionCount,
            summaryText);
    }

    private static void InspectPhysicalPlanForPerformance(
        PhysicalPlanNode node,
        List<EngineDiagnosticFinding> diagnostics)
    {
        if (node.Kind == PhysicalOperatorKind.KeyLookup && node.EstimatedRows >= 100.0)
        {
            diagnostics.Add(new EngineDiagnosticFinding(
                EngineDiagnosticCategory.Performance,
                "high-row-key-lookup",
                $"Key Lookup on '{node.Details.Table?.QualifiedName}' estimated for {node.EstimatedRows:F0} rows; consider covering index."));
        }

        if (node.Cost.SpillIoCost > 0.0)
        {
            diagnostics.Add(new EngineDiagnosticFinding(
                EngineDiagnosticCategory.Performance,
                "operator-memory-spill",
                $"Operator '{node.Description}' spills to tempdb (spill IO {node.Cost.SpillIoCost:F4})."));
        }

        if (node.Kind == PhysicalOperatorKind.NestedLoopsJoin
            && node.Children.Count == 2
            && node.Children[0].EstimatedRows >= 1000.0
            && node.Children[1].Kind is PhysicalOperatorKind.TableScan or PhysicalOperatorKind.ClusteredIndexScan or PhysicalOperatorKind.IndexScan)
        {
            diagnostics.Add(new EngineDiagnosticFinding(
                EngineDiagnosticCategory.Performance,
                "nested-loops-over-unindexed-scan",
                $"Nested Loops Join probes a full scan on inner input for {node.Children[0].EstimatedRows:F0} outer rows."));
        }

        foreach (var child in node.Children)
        {
            InspectPhysicalPlanForPerformance(child, diagnostics);
        }
    }

    private sealed class SelectStatementCollector : ModuleScopedVisitor
    {
        public List<(SelectStatement Statement, string? ModuleName)> Statements { get; } = [];

        public override void Visit(SelectStatement node)
        {
            Statements.Add((node, CurrentModuleName));
        }
    }
}
