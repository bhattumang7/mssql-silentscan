using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class RepeatedScalarSubqueryVerifier : RuleVerifier<ControlFlowRiskFinding>
{
    public override string RuleId => FindingRuleIds.ControlFlowRiskRepeatedScalarSubqueryRuleId;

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
                definition =>
                {
                    var module = written ?? definition;
                    var at = module.LastIndexOf(fragment, StringComparison.Ordinal);
                    return fragment.Length == 0 || at < 0 || module.IndexOf(fragment, StringComparison.Ordinal) == at ? module : module[..at] + replacement + module[(at + fragment.Length)..];
                },
                cancellationToken),
            static _ => false,
            options: new PerturbationOptions(PlanCompiledInModule: true, Claim: PlanClaims.FewerAccesses("T")));
    }
}
