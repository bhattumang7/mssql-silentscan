using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Lineage;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Migration;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.Predicates.DynamicSqlValue;
using SilentScan.Core.Rules;

namespace SilentScan.Core.Reporting;

public readonly record struct MigrationAnalysisExtras(EmpiricalCardinalityContext? Empirical = null, IReadOnlyList<double>? GrowthScaleFactors = null, ILiveRowValueFetcher? RowValueFetcher = null);

public static class CompatibilityMigrationAnalyzer
{
    private const int DefaultTargetCompatibilityLevel = 170;

    private const int Level130Boundary = 130;

    private static readonly int[] RelevantGlobalTraceFlags = [139, 2301, 2312, 2384, 2385, 2386, 2389, 2390, 2453, 4131, 4136, 4137, 4138, 4139, 4199, 8727, 9471, 9472, 9473, 9474, 9476, 9478, 9480, 9481, 9488, 9489, 9491, 10074, 10223, 11005, 11033, 11034, 11041, 11042, 11080];

    private static readonly string[] RelevantScopedConfigurations =
    [
        "TSQL_SCALAR_UDF_INLINING",
        "DEFERRED_COMPILATION_TV",
        "INTERLEAVED_EXECUTION_TVF",
        "BATCH_MODE_ON_ROWSTORE",
        "BATCH_MODE_ADAPTIVE_JOINS",
        "BATCH_MODE_MEMORY_GRANT_FEEDBACK",
        "ROW_MODE_MEMORY_GRANT_FEEDBACK",
        "PARAMETER_SNIFFING",
        "PARAMETER_SENSITIVE_PLAN_OPTIMIZATION",
        "OPTIONAL_PARAMETER_OPTIMIZATION",
        "CE_FEEDBACK",
        "CE_FEEDBACK_FOR_EXPRESSIONS",
        "DOP_FEEDBACK",
        "MEMORY_GRANT_FEEDBACK_PERCENTILE_GRANT",
        "MEMORY_GRANT_FEEDBACK_PERSISTENCE",
        "OPTIMIZED_PLAN_FORCING",
    ];

    private static readonly HashSet<string> LiveOnlyScannerKeys = new(StringComparer.Ordinal)
    {
        "TempTableExecShapeScanner",
        "ExecResultSetsShapeScanner",
        "DatabaseConfigurationScanner",
        "IndexDesignScanner",
        "StaleSelectStarViewScanner",
    };

    private static readonly Dictionary<string, string> RuleSummaries = BuildRuleSummaries();

    public static CompatibilityMigrationAdvisory Analyze(
        IReadOnlyList<SqlParseResult> parseResults,
        DatabaseCatalog catalog,
        LineageCatalog lineage,
        ScanReport currentReport,
        CompatibilityMigrationTarget target,
        MigrationAnalysisExtras extras = default)
    {
        var (empirical, growthScaleFactors, rowValueFetcher) = extras;

        var targetLevel = target.CompatibilityLevel ?? catalog.CompatibilityLevel ?? DefaultTargetCompatibilityLevel;
        bool? targetScopedLegacyCe = target.LegacyCardinalityEstimation ?? catalog.LegacyCardinalityEstimationEnabled;
        var currentLegacyCe = ResolveEffectiveLegacyCe(catalog.CompatibilityLevel, catalog.LegacyCardinalityEstimationEnabled, catalog.EnabledGlobalTraceFlags);
        var targetLegacyCe = ResolveEffectiveLegacyCe(targetLevel, targetScopedLegacyCe, catalog.EnabledGlobalTraceFlags)
            ?? (targetScopedLegacyCe ?? (targetLevel < 120));

        var environment = OptimizerEnvironment.From(catalog);
        var targetEnvWithPins = environment.Retarget(targetLevel, targetScopedLegacyCe, ignoreStatementPins: false);
        var targetEnvWithoutPins = environment.Retarget(targetLevel, targetScopedLegacyCe, ignoreStatementPins: true);

        var targetReportWithPins = ScanReportBuilder.BuildFromParseResults(
            parseResults, catalog.WithOptimizerEnvironment(targetEnvWithPins), resolvedLineage: lineage, progress: null, rowValueFetcher: rowValueFetcher, applyCatalogPasses: false);
        var targetReportWithoutPins = ScanReportBuilder.BuildFromParseResults(
            parseResults, catalog.WithOptimizerEnvironment(targetEnvWithoutPins), resolvedLineage: lineage, progress: null, rowValueFetcher: rowValueFetcher, applyCatalogPasses: false);

        var currentLevel = catalog.CompatibilityLevel;
        var crossing130 = currentLevel is { } cur
            && ((cur < Level130Boundary && targetLevel >= Level130Boundary)
                || (cur >= Level130Boundary && targetLevel < Level130Boundary));

        var currentItems = ExtractItems(currentReport, includeAdvisorySilentChanges: true, out var currentAdvisorySilent);
        var targetWithPinsItems = ExtractItems(targetReportWithPins, includeAdvisorySilentChanges: true, out var targetAdvisorySilent);
        var targetWithoutPinsItems = ExtractItems(targetReportWithoutPins, includeAdvisorySilentChanges: false, out _);

        var silentResultChanges = currentAdvisorySilent
            .Where(item => currentLevel is { } curLevel && curLevel < item.BoundaryLevel && targetLevel >= item.BoundaryLevel)
            .Select(item => item.Change)
            .ToList();
        if (currentLevel is { } curDown)
        {
            silentResultChanges.AddRange(
                targetAdvisorySilent
                    .Where(item => curDown >= item.BoundaryLevel && targetLevel < item.BoundaryLevel)
                    .Select(item => item.Change));
        }

        var (resolved, blockedByPin) = ClassifyCurrentItems(currentItems, targetWithPinsItems, targetWithoutPinsItems, crossing130, silentResultChanges);
        var introduced = CollectIntroduced(currentItems, targetWithPinsItems, crossing130, silentResultChanges);

        var pinnedStatements = PinnedStatementScanner.Scan(parseResults, catalog, targetLevel, targetLegacyCe, currentReport.DynamicSqlUnits);
        var environmentPins = BuildEnvironmentPins(catalog);
        var (planAssessments, planCoverage) = ComputePlanAssessments(parseResults, catalog, new CompatibilityLevels(currentLevel, targetLevel, currentLegacyCe, targetScopedLegacyCe, targetLegacyCe), empirical, growthScaleFactors, currentReport.DynamicSqlUnits);

        return new CompatibilityMigrationAdvisory(
            CurrentCompatibilityLevel: currentLevel,
            TargetCompatibilityLevel: targetLevel,
            CurrentLegacyCardinalityEstimation: currentLegacyCe,
            TargetLegacyCardinalityEstimation: targetLegacyCe,
            SilentResultChanges: SortChanges(silentResultChanges),
            Resolved: SortChanges(resolved),
            BlockedByPin: SortChanges(blockedByPin),
            Introduced: SortChanges(introduced),
            PinnedStatements: pinnedStatements,
            EnvironmentPins: environmentPins,
            PlanAssessmentsRaw: planAssessments,
            PlanCoverage: planCoverage);
    }

    private static bool? ResolveEffectiveLegacyCe(int? level, bool? scopedLegacyCe, IReadOnlySet<int>? globalTraceFlags)
    {
        if (globalTraceFlags is null)
        {
            return null;
        }

        var has9481 = globalTraceFlags.Contains(9481);
        var has2312 = globalTraceFlags.Contains(2312);
        var legacyRequested = scopedLegacyCe == true || has9481;
        if (has2312)
        {
            if (legacyRequested)
            {
                return level is { } lvl ? lvl < 120 : null;
            }

            if (scopedLegacyCe is false || level is >= 120)
            {
                return false;
            }

            return null;
        }

        if (legacyRequested)
        {
            return true;
        }

        if (level is < 120)
        {
            return true;
        }

        return level is not null && scopedLegacyCe is false ? false : null;
    }

    private readonly record struct CompatibilityLevels(int? CurrentLevel, int TargetLevel, bool? CurrentLegacyCe, bool? TargetScopedLegacyCe, bool TargetLegacyCe);

    private static (IReadOnlyList<PlanMigrationAssessment> Assessments, PlanMigrationCoverageSummary? Coverage) ComputePlanAssessments(
        IReadOnlyList<SqlParseResult> parseResults,
        DatabaseCatalog catalog,
        CompatibilityLevels levels,
        EmpiricalCardinalityContext? empirical,
        IReadOnlyList<double>? growthScaleFactors,
        IReadOnlyList<ParsedDynamicSqlUnit>? dynamicSqlUnits)
    {
        var (currentLevel, targetLevel, currentLegacyCe, targetScopedLegacyCe, targetLegacyCe) = levels;

        if (!catalog.Tables.Any(t => t.RowCount is > 0))
        {
            return ([], null);
        }

        if (currentLevel == targetLevel && currentLegacyCe == targetLegacyCe)
        {
            return ([], null);
        }

        var currentOptions = CardinalityModelOptions.From(catalog);
        var targetCatalog = catalog.WithOptimizerEnvironment(
            OptimizerEnvironment.From(catalog).Retarget(targetLevel, targetScopedLegacyCe, ignoreStatementPins: false));
        var targetOptions = CardinalityModelOptions.From(targetCatalog);
        var batch = PlanRegressionAnalyzer.AnalyzeScriptsWithCoverage(parseResults, catalog, currentOptions, targetOptions, empirical, growthScaleFactors, dynamicSqlUnits);
        return (batch.Assessments, batch.Coverage);
    }

    private static (List<MigrationFindingChange> Resolved, List<MigrationFindingChange> BlockedByPin) ClassifyCurrentItems(
        List<ExtractedItem> currentItems,
        List<ExtractedItem> targetWithPinsItems,
        List<ExtractedItem> targetWithoutPinsItems,
        bool crossing130,
        List<MigrationFindingChange> silentResultChanges)
    {
        var remainingWithPins = CountKeys(targetWithPinsItems);
        var remainingWithoutPins = CountKeys(targetWithoutPinsItems);
        var silentKeys = new HashSet<FindingKey>(silentResultChanges.Select(s => new FindingKey(s.RuleId, s.SourcePath, s.Line, s.Column, s.Summary)));
        var resolved = new List<MigrationFindingChange>();
        var blockedByPin = new List<MigrationFindingChange>();

        foreach (var item in currentItems)
        {
            if (TryConsume(remainingWithPins, item.Key))
            {
                if (!TryConsume(remainingWithoutPins, item.Key))
                {
                    blockedByPin.Add(item.Change);
                }
            }
            else if (!silentKeys.Contains(item.Key))
            {
                if (crossing130 && item.Change.RuleId is FindingRuleIds.WriteLossTemporalPrecisionLossRuleId or FindingRuleIds.WriteLossTemporalScaleNarrowingRuleId)
                {
                    silentResultChanges.Add(item.Change);
                }
                else
                {
                    resolved.Add(item.Change);
                }
            }
        }

        return (resolved, blockedByPin);
    }

    private static List<MigrationFindingChange> CollectIntroduced(
        List<ExtractedItem> currentItems,
        List<ExtractedItem> targetWithPinsItems,
        bool crossing130,
        List<MigrationFindingChange> silentResultChanges)
    {
        var remainingCurrent = CountKeys(currentItems);
        var silentKeys = new HashSet<FindingKey>(silentResultChanges.Select(s => new FindingKey(s.RuleId, s.SourcePath, s.Line, s.Column, s.Summary)));
        var introduced = new List<MigrationFindingChange>();

        foreach (var item in targetWithPinsItems)
        {
            if (TryConsume(remainingCurrent, item.Key))
            {
                continue;
            }

            if (silentKeys.Contains(item.Key))
            {
                continue;
            }

            var change = item.Change;
            if (crossing130 && change.RuleId is FindingRuleIds.WriteLossTemporalPrecisionLossRuleId or FindingRuleIds.WriteLossTemporalScaleNarrowingRuleId)
            {
                silentResultChanges.Add(change);
            }
            else
            {
                introduced.Add(change);
            }
        }

        return introduced;
    }

    private readonly record struct FindingKey(string RuleId, string SourcePath, int Line, int Column, string Summary);

    private readonly record struct ExtractedItem(FindingKey Key, MigrationFindingChange Change);

    private readonly record struct AdvisorySilentItem(int BoundaryLevel, MigrationFindingChange Change);

    private static List<ExtractedItem> ExtractItems(
        ScanReport report,
        bool includeAdvisorySilentChanges,
        out List<AdvisorySilentItem> advisorySilentChanges)
    {
        advisorySilentChanges = [];
        var items = new List<ExtractedItem>();

        foreach (var (scannerKey, findings) in report.FindingsByRuleId)
        {
            if (LiveOnlyScannerKeys.Contains(scannerKey))
            {
                continue;
            }

            foreach (var finding in findings)
            {
                var ruleId = ResolveRuleId(finding, scannerKey);
                var change = new MigrationFindingChange(
                    ruleId,
                    finding.Location.SourcePath,
                    finding.Location.Line,
                    finding.Location.Column,
                    Summarize(finding, ruleId),
                    finding.Confidence);

                if (AdvisoryBoundaryLevel(finding) is { } boundaryLevel)
                {
                    if (includeAdvisorySilentChanges)
                    {
                        advisorySilentChanges.Add(new AdvisorySilentItem(boundaryLevel, change));
                    }

                    continue;
                }

                items.Add(new ExtractedItem(new FindingKey(ruleId, change.SourcePath, change.Line, change.Column, KeySummary(finding, change.Summary)), change));
            }
        }

        return items;
    }

    private static int? AdvisoryBoundaryLevel(IFinding finding) => finding switch
    {
        LevelSemanticsFinding { Advisory: true } levelSemantics => LevelSemantics.BoundaryLevelOf(levelSemantics.Kind),
        DateTimeEqualityFinding { Advisory: true } => LevelSemantics.BoundaryLevel,
        _ => null,
    };

    private static string ResolveRuleId(IFinding finding, string fallback) => finding switch
    {
        SargabilityFinding f => FindingRuleIds.Tier1RuleId(f.Kind),
        TypedPredicateFinding f => FindingRuleIds.VerdictRuleId(f.Verdict),
        WriteLossFinding f => FindingRuleIds.WriteLossRuleId(f.Kind),
        QueryAntiPatternFinding f => FindingRuleIds.QueryAntiPatternRuleId(f.Kind),
        ControlFlowRiskFinding f => FindingRuleIds.ControlFlowRiskRuleId(f.Kind),
        DeprecatedSyntaxFinding f => FindingRuleIds.DeprecatedSyntaxRuleId(f.Kind),
        ForcedSerialFinding f => FindingRuleIds.ForcedSerialRuleId(f.Kind),
        ForcedParameterizationFinding f => FindingRuleIds.ForcedParameterizationRuleId(f.Kind),
        LevelSemanticsFinding f => FindingRuleIds.LevelSemanticsRuleId(f.Kind),
        ScalarUdfFinding f => FindingRuleIds.ScalarUdfRuleId(f.Kind),
        TvfFenceFinding f => FindingRuleIds.TvfFenceRuleId(f.Kind),
        WindowFrameFinding f => FindingRuleIds.WindowFrameRuleId(f.Kind),
        BoundedStringBuiltinTruncationFinding f => FindingRuleIds.BoundedStringBuiltinTruncationRuleId(f.Kind),
        TransactionHygieneFinding f => FindingRuleIds.TransactionHygieneRuleId(f.Kind),
        CartesianJoinFinding f => FindingRuleIds.CartesianJoinRuleId(f.Kind),
        ViewOrderingFinding f => FindingRuleIds.ViewOrderingRuleId(f.Kind),
        IndexHintFinding f => FindingRuleIds.IndexHintRuleId(f.Kind),
        SetOptionFinding f => FindingRuleIds.SetOptionRuleId(f.Kind),
        IndexCoverageFinding f => FindingRuleIds.IndexCoverageRuleId(f.Kind),
        TriggerCorrectnessFinding f => FindingRuleIds.TriggerCorrectnessRuleId(f.Kind),
        UntrustedConstraintFinding f => FindingRuleIds.UntrustedConstraintRuleId(f.Kind),
        CheckConstraintFinding f => FindingRuleIds.CheckConstraintRuleId(f.Kind),
        CheckConstraintPredicateContradictionFinding f => FindingRuleIds.CheckConstraintPredicateContradictionRuleId(f.Kind),
        UnindexedTempTableUsageFinding f => FindingRuleIds.UnindexedTempTableUsageRuleId(f.Kind),
        UnparameterizedDynamicSqlFinding f => FindingRuleIds.UnparameterizedDynamicSqlRuleId(f.Kind),
        MaxTypedColumnFinding f => FindingRuleIds.MaxTypedColumnRuleId(f.Kind),
        DynamicDataMaskingFinding f => FindingRuleIds.DynamicDataMaskingRuleId(f.Kind),
        CompatibilityPerformanceFinding f => FindingRuleIds.CompatibilityPerformanceRuleId(f.Kind),
        DateTimeEqualityFinding => FindingRuleIds.DateTimeEqualityRuleId,
        _ => finding.GetType().GetProperty("RuleId")?.GetValue(finding) as string ?? fallback,
    };

    private static string KeySummary(IFinding finding, string summary)
    {
        if (finding is QueryAntiPatternFinding { Kind: QueryAntiPatternFindingKind.TableVariableLowCompatEstimate })
        {
            var paren = summary.IndexOf(" (", StringComparison.Ordinal);
            return paren > 0 ? summary[..paren] : summary;
        }

        return summary;
    }

    private static string Summarize(IFinding finding, string ruleId) => finding switch
    {
        LevelSemanticsFinding levelSemantics => $"{levelSemantics.Expression}: {levelSemantics.Detail}",
        CompatibilityPerformanceFinding compatPerf => $"{compatPerf.TargetName}: {compatPerf.Detail}",
        DateTimeEqualityFinding dateTimeEquality => $"{dateTimeEquality.DateTimeOperand} {dateTimeEquality.Comparison} {dateTimeEquality.FinerOperand} ({dateTimeEquality.FinerTypeDisplay})",
        QueryAntiPatternFinding antiPattern => antiPattern.DetailText,
        ScalarUdfFinding udf => $"{udf.FunctionQualifiedName} ({udf.Kind})",
        TvfFenceFinding fence => $"{fence.FunctionQualifiedName} ({fence.Kind})",
        _ => RuleSummaries.TryGetValue(ruleId, out var summary) ? summary : ruleId,
    };

    private static Dictionary<FindingKey, int> CountKeys(IEnumerable<ExtractedItem> items)
    {
        var counts = new Dictionary<FindingKey, int>();
        foreach (var key in items.Select(item => item.Key))
        {
            counts[key] = counts.GetValueOrDefault(key) + 1;
        }

        return counts;
    }

    private static bool TryConsume(Dictionary<FindingKey, int> counts, FindingKey key)
    {
        if (!counts.TryGetValue(key, out var remaining) || remaining <= 0)
        {
            return false;
        }

        counts[key] = remaining - 1;
        return true;
    }

    private static IReadOnlyList<MigrationFindingChange> SortChanges(List<MigrationFindingChange> changes) =>
        [
            .. changes
                .OrderBy(c => c.SourcePath, StringComparer.Ordinal)
                .ThenBy(c => c.Line)
                .ThenBy(c => c.Column)
                .ThenBy(c => c.RuleId, StringComparer.Ordinal),
        ];

    private static EnvironmentPinSummary BuildEnvironmentPins(DatabaseCatalog catalog)
    {
        var activeFlags = catalog.EnabledGlobalTraceFlags is { } flags
            ? RelevantGlobalTraceFlags.Where(flags.Contains).OrderBy(f => f).ToList()
            : [];
        var disabledConfigs = RelevantScopedConfigurations
            .Where(catalog.IsScopedConfigurationDisabled)
            .ToList();

        return new EnvironmentPinSummary(
            activeFlags,
            disabledConfigs,
            catalog.QueryOptimizerHotfixesEnabled,
            catalog.PlanGuidesUnreadable,
            catalog.QueryStoreHintsUnreadable);
    }

    private static Dictionary<string, string> BuildRuleSummaries()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var rule in Core.Reporting.RuleCatalog.BaseRules)
        {
            var period = rule.Summary.IndexOf('.');
            var firstSentence = period > 0 ? rule.Summary[..(period + 1)] : rule.Summary;
            map[rule.Id] = firstSentence;
        }

        return map;
    }
}
