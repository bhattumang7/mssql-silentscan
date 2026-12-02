using System.Text.RegularExpressions;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class FilteredIndexParameterVerifier : RuleVerifier<FilteredIndexParameterMismatchFinding>
{
    public override string RuleId => FindingRuleIds.FilteredIndexParameterMismatchRuleId;

    protected override Perturbation Describe(FilteredIndexParameterMismatchFinding finding)
    {
        if (finding.IndexName is not { } index)
        {
            return Perturbation.NotApplicable("The finding does not name the filtered index.");
        }

        var statement = VerifierRegex.Create(
            @"(\bWHERE\b(?:(?!OPTION)[^;])*" + Regex.Escape(finding.VariableName) + @"\b(?:(?!OPTION)[^;])*)(;)",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
        return new Perturbation(
            [],
            Difference.PlanChanged,
            static (_, _, _) => Task.FromResult(0),
            (connection, transaction, cancellationToken) => ModuleRecompiler.RecompileAsync(
                connection, transaction, finding.SourcePath, string.Empty,
                definition => PlanClaims.ReplaceCovering(statement, definition, finding.Line, "$1 OPTION (RECOMPILE)$2"), cancellationToken),
            static _ => false,
            options: new PerturbationOptions(
                PlanCompiledInModule: true,
                Claim: PlanClaims.IndexUseGained(index, new FlaggedStatement(finding.SourcePath, finding.Line))));
    }
}
