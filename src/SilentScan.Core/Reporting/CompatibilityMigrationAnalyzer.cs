using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Lineage;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Migration;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Core.Reporting;

public static class CompatibilityMigrationAnalyzer
{
    private const int DefaultTargetCompatibilityLevel = 170;

    private const int Level130Boundary = 130;

    private static readonly int[] RelevantGlobalTraceFlags = [4136, 4199, 8727, 9481, 2312, 10223, 11005, 11033, 11034, 11041, 11042, 11080];

    private static readonly string[] RelevantScopedConfigurations =
    [
        "TSQL_SCALAR_UDF_INLINING",
        "DEFERRED_COMPILATION_TV",
        "INTERLEAVED_EXECUTION_TVF",
        "BATCH_MODE_ON_ROWSTORE",
        "PARAMETER_SNIFFING",
        "PARAMETER_SENSITIVE_PLAN_OPTIMIZATION",
        "OPTIONAL_PARAMETER_OPTIMIZATION",
    ];

    private static readonly Dictionary<string, string> RuleSummaries = BuildRuleSummaries();

    public static CompatibilityMigrationAdvisory Analyze(
        IReadOnlyList<SqlParseResult> parseResults,
        DatabaseCatalog catalog,
        LineageCatalog lineage,
        ScanReport currentReport,
        CompatibilityMigrationTarget target,
        EmpiricalCardinalityContext? empirical = null,
        IReadOnlyList<double>? growthScaleFactors = null)
    {
        var targetLevel = target.CompatibilityLevel ?? catalog.CompatibilityLevel ?? DefaultTargetCompatibilityLevel;
        var targetLegacyCe = target.LegacyCardinalityEstimation ?? (targetLevel < 120 || catalog.LegacyCardinalityEstimationEnabled == true);

        var environment = OptimizerEnvironment.From(catalog);
        var targetEnvWithPins = environment.Retarget(targetLevel, targetLegacyCe, ignoreStatementPins: false);
        var targetEnvWithoutPins = environment.Retarget(targetLevel, targetLegacyCe, ignoreStatementPins: true);

        var targetReportWithPins = ScanReportBuilder.BuildFromParseResults(
            parseResults, catalog.WithOptimizerEnvironment(targetEnvWithPins), resolvedLineage: lineage, progress: null, rowValueFetcher: null, applyCatalogPasses: false);
        var targetReportWithoutPins = ScanReportBuilder.BuildFromParseResults(
            parseResults, catalog.WithOptimizerEnvironment(targetEnvWithoutPins), resolvedLineage: lineage, progress: null, rowValueFetcher: null, applyCatalogPasses: false);

        var currentLevel = catalog.CompatibilityLevel;
        var crossing130 = currentLevel is { } cur && cur < Level130Boundary && targetLevel >= Level130Boundary;

        var currentItems = ExtractItems(currentReport, includeAdvisorySilentChanges: true, out var currentAdvisorySilent);
        var targetWithPinsItems = ExtractItems(targetReportWithPins, includeAdvisorySilentChanges: false, out _);
        var targetWithoutPinsItems = ExtractItems(targetReportWithoutPins, includeAdvisorySilentChanges: false, out _);

        var silentResultChanges = currentAdvisorySilent
            .Where(item => currentLevel is { } curLevel && curLevel < item.BoundaryLevel && targetLevel >= item.BoundaryLevel)
            .Select(item => item.Change)
            .ToList();
        var (resolved, blockedByPin) = ClassifyCurrentItems(currentItems, targetWithPinsItems, targetWithoutPinsItems);
        var introduced = CollectIntroduced(currentItems, targetWithPinsItems, crossing130, silentResultChanges);

        var pinnedStatements = PinnedStatementScanner.Scan(parseResults, catalog, targetLevel, targetLegacyCe);
        var environmentPins = BuildEnvironmentPins(catalog);
        var (planAssessments, planCoverage) = ComputePlanAssessments(parseResults, catalog, currentLevel, targetLevel, targetLegacyCe, empirical, growthScaleFactors);

        return new CompatibilityMigrationAdvisory(
            CurrentCompatibilityLevel: currentLevel,
            TargetCompatibilityLevel: targetLevel,
            CurrentLegacyCardinalityEstimation: catalog.LegacyCardinalityEstimationEnabled,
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

    private static (IReadOnlyList<PlanMigrationAssessment> Assessments, PlanMigrationCoverageSummary? Coverage) ComputePlanAssessments(
        IReadOnlyList<SqlParseResult> parseResults,
        DatabaseCatalog catalog,
        int? currentLevel,
        int targetLevel,
        bool targetLegacyCe,
        EmpiricalCardinalityContext? empirical,
        IReadOnlyList<double>? growthScaleFactors)
    {
        if (!catalog.Tables.Any(t => t.RowCount is > 0))
        {
            return ([], null);
        }

        if (currentLevel == targetLevel && catalog.LegacyCardinalityEstimationEnabled == targetLegacyCe)
        {
            return ([], null);
        }

        var currentOptions = CardinalityModelOptions.From(catalog);
        var targetCatalog = catalog.WithOptimizerEnvironment(
            OptimizerEnvironment.From(catalog).Retarget(targetLevel, targetLegacyCe, ignoreStatementPins: false));
        var targetOptions = CardinalityModelOptions.From(targetCatalog);
        var batch = PlanRegressionAnalyzer.AnalyzeScriptsWithCoverage(parseResults, catalog, currentOptions, targetOptions, empirical, growthScaleFactors);
        return (batch.Assessments, batch.Coverage);
    }

    private static (List<MigrationFindingChange> Resolved, List<MigrationFindingChange> BlockedByPin) ClassifyCurrentItems(
        List<ExtractedItem> currentItems,
        List<ExtractedItem> targetWithPinsItems,
        List<ExtractedItem> targetWithoutPinsItems)
    {
        var remainingWithPins = CountKeys(targetWithPinsItems);
        var remainingWithoutPins = CountKeys(targetWithoutPinsItems);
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
            else
            {
                resolved.Add(item.Change);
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
        var introduced = new List<MigrationFindingChange>();

        foreach (var change in targetWithPinsItems.Where(item => !TryConsume(remainingCurrent, item.Key)).Select(item => item.Change))
        {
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

    private readonly record struct FindingKey(string RuleId, string SourcePath, int Line, int Column);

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

                items.Add(new ExtractedItem(new FindingKey(ruleId, change.SourcePath, change.Line, change.Column), change));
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

    private static string ResolveRuleId(IFinding finding, string fallback) =>
        finding.GetType().GetProperty("RuleId")?.GetValue(finding) as string ?? fallback;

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
