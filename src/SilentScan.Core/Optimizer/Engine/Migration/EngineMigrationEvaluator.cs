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

namespace SilentScan.Core.Optimizer.Engine.Migration;

public sealed class EngineMigrationEvaluator
{
    private const double RegressionRatioThreshold = 1.25;
    private const double RegressionAbsoluteCostFloor = 0.01;

    private static readonly (string HintName, Func<CardinalityModelOptions, CardinalityModelOptions> Apply)[] CandidateFixHints =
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

    public static PlanMigrationAssessment EvaluateStatement(
        SelectStatement statement,
        DatabaseCatalog catalog,
        string sourcePath,
        CardinalityModelOptions currentOptions,
        CardinalityModelOptions targetOptions,
        EmpiricalCardinalityContext? empirical = null,
        double scaleFactor = 1.0,
        EngineRuleRegistry? registry = null)
    {
        ArgumentNullException.ThrowIfNull(statement);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(currentOptions);
        ArgumentNullException.ThrowIfNull(targetOptions);

        var line = statement.StartLine;
        var col = statement.StartColumn;
        var scaledCatalog = ScaleCatalogRows(catalog, scaleFactor);
        var bound = SqlAlgebrizer.Bind(statement, scaledCatalog);
        var normalized = QueryNormalizer.Normalize(bound.Root, bound.ColRefs, scaledCatalog);

        if (normalized is RelUnmodeled unmodeled)
        {
            return new PlanMigrationAssessment(
                sourcePath, line, col, PlanMigrationVerdict.Unmodeled,
                string.Empty, string.Empty, 0.0, 0.0, scaleFactor, null, null,
                unmodeled.Reason);
        }

        var activeRegistry = registry ?? EngineRuleRegistry.CreateDefault();
        var emp = empirical ?? EmpiricalCardinalityContext.Empty;
        var queryHints = bound.QueryHints as IList<OptimizerHint> ?? [.. bound.QueryHints];
        var statementMaxDop = StatementHints.MaxDopValue(queryHints);
        var batchModeDisabledByHint = StatementHints.UsesHint(queryHints, "DISALLOW_BATCH_MODE")
            || StatementHints.UsesHint(queryHints, "DISABLE_BATCH_MODE_ON_ROWSTORE");
        var baseOldCostCtx = CostModelContext.From(scaledCatalog, statementMaxDop, currentOptions.EffectiveCompatibilityLevel, batchModeDisabledByHint);
        var baseNewCostCtx = CostModelContext.From(scaledCatalog, statementMaxDop, targetOptions.EffectiveCompatibilityLevel, batchModeDisabledByHint);
        var nonParallel = EngineCostingPipeline.EvaluateParallelEligibility(normalized, scaledCatalog, baseOldCostCtx, bound.QueryHints);

        var oldCostCtx = nonParallel != EngineNonParallelReason.None
            ? baseOldCostCtx with { EffectiveDop = 1 }
            : baseOldCostCtx;
        var newCostCtx = nonParallel != EngineNonParallelReason.None
            ? baseNewCostCtx with { EffectiveDop = 1 }
            : baseNewCostCtx;

        var oldResult = CascadesEngine.OptimizeRelOp(normalized, bound.ColRefs, currentOptions, oldCostCtx, activeRegistry, bound.QueryHints, scaledCatalog);
        var newResult = CascadesEngine.OptimizeRelOp(normalized, bound.ColRefs, targetOptions, newCostCtx, activeRegistry, bound.QueryHints, scaledCatalog);

        if (oldResult.Plan is null || newResult.Plan is null)
        {
            return new PlanMigrationAssessment(
                sourcePath, line, col, PlanMigrationVerdict.Unmodeled,
                string.Empty, string.Empty, 0.0, 0.0, scaleFactor, null, null,
                oldResult.UnmodeledReason ?? newResult.UnmodeledReason ?? "Plan optimization failed.");
        }

        var oldTruePlan = EnginePlanRecoster.Recost(oldResult.Plan, emp, oldCostCtx);
        var newTruePlan = EnginePlanRecoster.Recost(newResult.Plan, emp, newCostCtx);

        var oldSig = oldTruePlan.Signature();
        var newSig = newTruePlan.Signature();
        var oldTrueCost = oldTruePlan.Cost.SubtreeCost;
        var newTrueCost = newTruePlan.Cost.SubtreeCost;

        if (string.Equals(oldSig, newSig, StringComparison.Ordinal))
        {
            return new PlanMigrationAssessment(
                sourcePath, line, col, PlanMigrationVerdict.Unchanged,
                oldSig, newSig, oldTrueCost, newTrueCost, scaleFactor, null, null,
                "Plan shape is unchanged across migration target.");
        }

        var ratio = oldTrueCost > 0.0 ? newTrueCost / oldTrueCost : 1.0;
        var absDiff = newTrueCost - oldTrueCost;
        if (ratio >= RegressionRatioThreshold && absDiff >= RegressionAbsoluteCostFloor)
        {
            var (bestHint, fixedCost) = FindBestFixHint(
                normalized, bound.ColRefs, bound.QueryHints, scaledCatalog,
                targetOptions, newCostCtx, activeRegistry, emp, newTrueCost);

            return new PlanMigrationAssessment(
                sourcePath, line, col, PlanMigrationVerdict.Regression,
                oldSig, newSig, oldTrueCost, newTrueCost, scaleFactor, bestHint, fixedCost,
                $"True plan cost increased {ratio:F2}x from {oldTrueCost:F4} to {newTrueCost:F4}.");
        }

        if (oldTrueCost > 0.0 && newTrueCost <= oldTrueCost * 0.8 && (oldTrueCost - newTrueCost) >= RegressionAbsoluteCostFloor)
        {
            return new PlanMigrationAssessment(
                sourcePath, line, col, PlanMigrationVerdict.Improved,
                oldSig, newSig, oldTrueCost, newTrueCost, scaleFactor, null, null,
                $"Plan shape improved from {oldTrueCost:F4} to {newTrueCost:F4}.");
        }

        return new PlanMigrationAssessment(
            sourcePath, line, col, PlanMigrationVerdict.Safe,
            oldSig, newSig, oldTrueCost, newTrueCost, scaleFactor, null, null,
            "Plan shape changed with comparable true cost.");
    }

    public static PlanMigrationBatchResult EvaluateBatch(
        IReadOnlyList<(string SourcePath, SelectStatement Statement)> statements,
        DatabaseCatalog catalog,
        CardinalityModelOptions currentOptions,
        CardinalityModelOptions targetOptions,
        EmpiricalCardinalityContext? empirical = null,
        IReadOnlyList<double>? scaleFactors = null,
        EngineRuleRegistry? registry = null)
    {
        ArgumentNullException.ThrowIfNull(statements);
        ArgumentNullException.ThrowIfNull(catalog);
        ArgumentNullException.ThrowIfNull(currentOptions);
        ArgumentNullException.ThrowIfNull(targetOptions);

        var scales = scaleFactors is { Count: > 0 } ? scaleFactors : [1.0];
        var activeRegistry = registry ?? EngineRuleRegistry.CreateDefault();
        var assessments = new List<PlanMigrationAssessment>(statements.Count * scales.Count);
        var unmodeledReasons = new Dictionary<string, int>(StringComparer.Ordinal);
        var modeledCount = 0;

        foreach (var (sourcePath, stmt) in statements)
        {
            foreach (var scale in scales)
            {
                var assessment = EvaluateStatement(
                    stmt, catalog, sourcePath, currentOptions, targetOptions, empirical, scale, activeRegistry);
                assessments.Add(assessment);

                if (assessment.Verdict == PlanMigrationVerdict.Unmodeled)
                {
                    unmodeledReasons.TryGetValue(assessment.Summary, out var count);
                    unmodeledReasons[assessment.Summary] = count + 1;
                }
                else
                {
                    modeledCount++;
                }
            }
        }

        var reasonCounts = unmodeledReasons
            .OrderByDescending(kv => kv.Value)
            .Select(kv => new UnmodeledReasonCount(kv.Key, kv.Value))
            .ToList();

        var coverage = new PlanMigrationCoverageSummary(
            assessments.Count,
            modeledCount,
            assessments.Count - modeledCount,
            reasonCounts);

        return new PlanMigrationBatchResult(assessments, coverage);
    }

    private static (string? HintName, double? FixedCost) FindBestFixHint(
        RelOp normalized,
        ColRefTable colRefs,
        IReadOnlyList<OptimizerHint> hints,
        DatabaseCatalog catalog,
        CardinalityModelOptions targetOptions,
        CostModelContext targetCostCtx,
        EngineRuleRegistry registry,
        EmpiricalCardinalityContext empirical,
        double regressedCost)
    {
        string? bestHint = null;
        var bestCost = regressedCost;

        foreach (var (hintName, apply) in CandidateFixHints)
        {
            var candidateOpts = apply(targetOptions);
            var candidateResult = CascadesEngine.OptimizeRelOp(
                normalized, colRefs, candidateOpts, targetCostCtx, registry, hints, catalog);
            if (candidateResult.Plan is null)
            {
                continue;
            }

            var recosted = EnginePlanRecoster.Recost(candidateResult.Plan, empirical, targetCostCtx);
            if (recosted.Cost.SubtreeCost < bestCost * 0.95)
            {
                bestCost = recosted.Cost.SubtreeCost;
                bestHint = hintName;
            }
        }

        if (targetCostCtx.BatchModeEnabled)
        {
            var noBatchCtx = targetCostCtx with { BatchModeEnabled = false };
            var noBatchResult = CascadesEngine.OptimizeRelOp(
                normalized, colRefs, targetOptions, noBatchCtx, registry, hints, catalog);
            if (noBatchResult.Plan is not null)
            {
                var recosted = EnginePlanRecoster.Recost(noBatchResult.Plan, empirical, noBatchCtx);
                if (recosted.Cost.SubtreeCost < bestCost * 0.95)
                {
                    bestCost = recosted.Cost.SubtreeCost;
                    bestHint = "DISALLOW_BATCH_MODE";
                }
            }
        }

        return bestHint is not null ? (bestHint, bestCost) : (null, null);
    }

    private static DatabaseCatalog ScaleCatalogRows(DatabaseCatalog catalog, double scaleFactor) =>
        Math.Abs(scaleFactor - 1.0) > 1e-9
            ? CatalogStatisticsScaler.ScaleCatalog(catalog, scaleFactor)
            : catalog;
}
