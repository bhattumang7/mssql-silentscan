using System.Text.RegularExpressions;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class DynamicCursorVerifier : RuleVerifier<ForcedSerialFinding>
{
    public override string RuleId => FindingRuleIds.ForcedSerialDynamicCursorRuleId;

    protected override Perturbation Describe(ForcedSerialFinding finding)
    {
        if (finding.DetailText is not { Length: > 0 } cursor)
        {
            return Perturbation.NotApplicable("The finding does not carry the cursor name.");
        }

        var declaration = VerifierRegex.Create(
            @"(?<head>\b" + Regex.Escape(cursor) + @"\s+CURSOR\b[^;]*?)\bDYNAMIC\b", RegexOptions.IgnoreCase);
        string? original = null;
        return new Perturbation(
            [],
            Difference.PlanChanged,
            (connection, transaction, cancellationToken) => ModuleRecompiler.RecompileAsync(
                connection,
                transaction,
                finding.SourcePath,
                string.Empty,
                definition =>
                {
                    original = definition;
                    return declaration.Replace(definition, "${head}STATIC", 1);
                },
                cancellationToken),
            (connection, transaction, cancellationToken) => ModuleRecompiler.RecompileAsync(
                connection,
                transaction,
                finding.SourcePath,
                string.Empty,
                definition => original ?? definition,
                cancellationToken),
            static _ => false,
            options: new PerturbationOptions(
                PlanCompiledInModule: true,
                Claim: new PlanClaim(
                    static (before, after) => before.HasParallelOperator && !after.HasParallelOperator,
                    "the parallel operators of the cursor's query gone when the cursor is DYNAMIC instead of STATIC")));
    }
}
