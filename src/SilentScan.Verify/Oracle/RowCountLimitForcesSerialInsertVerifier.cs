using System.Text.RegularExpressions;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class RowCountLimitForcesSerialInsertVerifier : RuleVerifier<ForcedSerialFinding>
{
    public override string RuleId => FindingRuleIds.ForcedSerialRowCountLimitForcesSerialInsertRuleId;

    protected override Perturbation Describe(ForcedSerialFinding finding)
    {
        var table = finding.DetailText ?? string.Empty;
        var limit = VerifierRegex.Create(@"\bSET\s+ROWCOUNT\s+[1-9]\d*", RegexOptions.IgnoreCase);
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
                connection, transaction, finding.SourcePath, string.Empty, definition =>
                {
                    var module = written ?? definition;
                    return module.Replace("[", string.Empty, StringComparison.Ordinal).Replace("]", string.Empty, StringComparison.Ordinal).Contains(table, StringComparison.OrdinalIgnoreCase)
                        ? limit.Replace(module, "SET ROWCOUNT 0")
                        : module;
                }, cancellationToken),
            static _ => false,
            options: new PerturbationOptions(PlanCompiledInModule: true, Claim: PlanClaims.InsertGainedParallelZone()));
    }
}
