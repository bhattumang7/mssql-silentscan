using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Migration;

namespace SilentScan.Core.Optimizer.Engine.Migration;

public sealed record CompatibilityUpgradeReport(
    int CurrentCompatibilityLevel,
    int TargetCompatibilityLevel,
    PlanMigrationBatchResult PlanMigrations,
    IReadOnlyList<EngineDiagnosticFinding> Diagnostics,
    int RegressionCount,
    int ImprovedCount,
    int UnchangedCount);

public static class CompatibilityUpgradeAdvisor
{
    public static CompatibilityUpgradeReport AnalyzeUpgrade(
        IReadOnlyList<(string SourcePath, SelectStatement Statement)> statements,
        DatabaseCatalog catalog,
        int targetCompatibilityLevel,
        bool? targetLegacyCe = null,
        EmpiricalCardinalityContext? empirical = null,
        IReadOnlyList<double>? scaleFactors = null)
    {
        ArgumentNullException.ThrowIfNull(statements);
        ArgumentNullException.ThrowIfNull(catalog);

        var currentLevel = catalog.CompatibilityLevel ?? 160;
        var currentOptions = CardinalityModelOptions.From(catalog);

        var targetScopedLegacy = targetLegacyCe ?? catalog.LegacyCardinalityEstimationEnabled ?? (targetCompatibilityLevel < 120);
        var targetEnv = OptimizerEnvironment.From(catalog).Retarget(
            targetCompatibilityLevel,
            targetScopedLegacy,
            ignoreStatementPins: false);
        var targetCatalog = catalog.WithOptimizerEnvironment(targetEnv);
        var targetOptions = CardinalityModelOptions.From(targetCatalog);

        var batchResult = EngineMigrationEvaluator.EvaluateBatch(
            statements,
            catalog,
            currentOptions,
            targetOptions,
            empirical,
            scaleFactors);

        var allDiagnostics = new List<EngineDiagnosticFinding>();
        foreach (var (_, stmt) in statements)
        {
            allDiagnostics.AddRange(EngineDiagnosticsScanner.AnalyzeStatement(stmt, catalog, targetCompatibilityLevel));
        }

        var regressions = 0;
        var improved = 0;
        var unchanged = 0;
        foreach (var a in batchResult.Assessments)
        {
            switch (a.Verdict)
            {
                case PlanMigrationVerdict.Regression:
                    regressions++;
                    break;
                case PlanMigrationVerdict.Improved:
                    improved++;
                    break;
                case PlanMigrationVerdict.Unchanged:
                    unchanged++;
                    break;
            }
        }

        return new CompatibilityUpgradeReport(
            currentLevel,
            targetCompatibilityLevel,
            batchResult,
            allDiagnostics,
            regressions,
            improved,
            unchanged);
    }
}
