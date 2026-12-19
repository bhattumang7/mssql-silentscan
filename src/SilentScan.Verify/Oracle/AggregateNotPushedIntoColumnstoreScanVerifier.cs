using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class AggregateNotPushedIntoColumnstoreScanVerifier : RuleVerifier<ControlFlowRiskFinding>
{
    public override string RuleId => FindingRuleIds.ControlFlowRiskAggregateNotPushedIntoColumnstoreScanRuleId;

    protected override Perturbation Describe(ControlFlowRiskFinding finding)
    {
        var fragment = finding.RewritableFragmentText ?? string.Empty;
        var replacement = finding.ReplacementFragmentText ?? string.Empty;
        string? written = null;
        return new Perturbation(
            [],
            Difference.PlanChanged,
            (connection, transaction, cancellationToken) => ModuleRecompiler.RecompileAsync(
                connection, transaction, finding.SourcePath, string.Empty,
                definition =>
                {
                    written = definition;
                    return definition;
                },
                cancellationToken),
            (connection, transaction, cancellationToken) => ModuleRecompiler.RecompileAsync(
                connection, transaction, finding.SourcePath, string.Empty,
                definition => fragment.Length == 0 ? written ?? definition : (written ?? definition).Replace(fragment, replacement, StringComparison.Ordinal), cancellationToken),
            static _ => false,
            options: new PerturbationOptions(
                PlanCompiledInModule: true,
                Claim: new PlanClaim(
                    (before, after) => !before.AggregatesInsideTheScan() && after.AggregatesInsideTheScan(),
                    "rows aggregated inside the columnstore scan once the aggregate is removed")));
    }
}
