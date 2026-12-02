using System.Text.RegularExpressions;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class IdentityIntoSerialInsertVerifier : RuleVerifier<ForcedSerialFinding>
{
    public override string RuleId => FindingRuleIds.ForcedSerialIdentityIntoSerialInsertRuleId;

    protected override Perturbation Describe(ForcedSerialFinding finding)
    {
        var identity = VerifierRegex.Create(@"\bIDENTITY\s*\(\s*\w+(?:\s*\(\s*\d+\s*(?:,\s*\d+\s*)?\))?\s*,\s*\d+\s*,\s*\d+\s*\)", RegexOptions.IgnoreCase);
        return new Perturbation(
            [],
            Difference.PlanChanged,
            static (_, _, _) => Task.FromResult(0),
            (connection, transaction, cancellationToken) => ModuleRecompiler.RecompileAsync(
                connection, transaction, finding.SourcePath, string.Empty,
                definition => PlanClaims.ReplaceCovering(identity, definition, finding.Line, "CAST(0 AS BIGINT)"), cancellationToken),
            static _ => false,
            options: new PerturbationOptions(
                PlanCompiledInModule: true,
                Claim: PlanClaims.InsertMovedIntoParallelZone(new FlaggedStatement(finding.SourcePath, finding.Line))));
    }
}
