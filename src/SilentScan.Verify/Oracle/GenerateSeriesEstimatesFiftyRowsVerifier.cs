using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class GenerateSeriesEstimatesFiftyRowsVerifier : RuleVerifier<ControlFlowRiskFinding>
{
    public override string RuleId => FindingRuleIds.ControlFlowRiskGenerateSeriesEstimatesFiftyRowsRuleId;

    protected override Perturbation Describe(ControlFlowRiskFinding finding)
    {
        var variable = finding.RewritableFragmentText ?? string.Empty;
        var replacement = finding.ReplacementFragmentText ?? string.Empty;
        var bound = VerifierRegex.Create(@"(GENERATE_SERIES\s*\([^,]+,\s*)" + System.Text.RegularExpressions.Regex.Escape(variable) + @"(?![\w@])", System.Text.RegularExpressions.RegexOptions.IgnoreCase);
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
                definition => variable.Length == 0 ? written ?? definition : bound.Replace(written ?? definition, "${1}" + replacement), cancellationToken),
            static _ => false,
            options: new PerturbationOptions(
                PlanCompiledInModule: true,
                Claim: new PlanClaim(
                    (before, after) => before.TableFunctionEstimate("GENERATE_SERIES") is >= 49.5 and <= 50.5
                        && after.TableFunctionEstimate("GENERATE_SERIES") is > 50.5,
                    "a 50 row estimate for GENERATE_SERIES that a literal bound removes")));
    }
}
