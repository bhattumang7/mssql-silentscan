using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class DistinctAggregatesReadInputTwiceVerifier : RuleVerifier<ControlFlowRiskFinding>
{
    public override string RuleId => FindingRuleIds.ControlFlowRiskDistinctAggregatesReadInputTwiceRuleId;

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
                definition => (written ?? definition).Replace(fragment, replacement, StringComparison.Ordinal), cancellationToken),
            static _ => false,
            options: new PerturbationOptions(PlanCompiledInModule: true, Claim: PlanClaims.FewerAccesses("T")));
    }
}
