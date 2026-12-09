using SilentScan.Core.Optimizer.Migration;
using SilentScan.Core.Predicates;

namespace SilentScan.Core.Reporting;

public sealed record CompatibilityMigrationTarget(int? CompatibilityLevel, bool? LegacyCardinalityEstimation);

public sealed record MigrationFindingChange(
    string RuleId,
    string SourcePath,
    int Line,
    int Column,
    string Summary,
    FindingConfidence Confidence);

public sealed record EnvironmentPinSummary(
    IReadOnlyList<int> ActiveGlobalTraceFlags,
    IReadOnlyList<string> DisabledScopedConfigurations,
    bool QueryOptimizerHotfixesEnabled,
    bool PlanGuidesUnreadable,
    bool QueryStoreHintsUnreadable);

public sealed record CompatibilityMigrationAdvisory(
    int? CurrentCompatibilityLevel,
    int TargetCompatibilityLevel,
    bool? CurrentLegacyCardinalityEstimation,
    bool TargetLegacyCardinalityEstimation,
    IReadOnlyList<MigrationFindingChange> SilentResultChanges,
    IReadOnlyList<MigrationFindingChange> Resolved,
    IReadOnlyList<MigrationFindingChange> BlockedByPin,
    IReadOnlyList<MigrationFindingChange> Introduced,
    IReadOnlyList<PinnedStatementInfo> PinnedStatements,
    EnvironmentPinSummary EnvironmentPins,
    IReadOnlyList<PlanMigrationAssessment>? PlanAssessmentsRaw = null,
    PlanMigrationCoverageSummary? PlanCoverage = null)
{
    public IReadOnlyList<PlanMigrationAssessment> PlanAssessments => PlanAssessmentsRaw ?? [];
}
