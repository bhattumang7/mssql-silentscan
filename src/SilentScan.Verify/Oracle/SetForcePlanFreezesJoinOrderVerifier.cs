using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class SetForcePlanFreezesJoinOrderVerifier : RuleVerifier<ControlFlowRiskFinding>
{
    public override string RuleId => FindingRuleIds.ControlFlowRiskSetForcePlanFreezesJoinOrderRuleId;

    protected override Perturbation Describe(ControlFlowRiskFinding finding)
    {
        string? written = null;
        return new Perturbation(
            [],
            Difference.PlanChanged,
            (connection, transaction, cancellationToken) => ModuleRecompiler.RecompileAsync(
                connection, transaction, finding.SourcePath, string.Empty,
                definition =>
                {
                    written = definition;
                    return definition.Replace("SET FORCEPLAN ON", "SET FORCEPLAN OFF", StringComparison.OrdinalIgnoreCase);
                },
                cancellationToken),
            (connection, transaction, cancellationToken) => ModuleRecompiler.RecompileAsync(
                connection, transaction, finding.SourcePath, string.Empty, definition => written ?? definition, cancellationToken),
            static _ => false,
            options: new PerturbationOptions(PlanCompiledInModule: true));
    }
}
