using System.Text.RegularExpressions;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class LocalVariablePredicateVerifier : RuleVerifier<LocalVariablePredicateFinding>
{
    public override string RuleId => FindingRuleIds.LocalVariablePredicateRuleId;

    protected override Perturbation Describe(LocalVariablePredicateFinding finding)
    {
        var statement = VerifierRegex.Create(
            @"(\bWHERE\b(?:(?!OPTION)[^;])*" + Regex.Escape(finding.VariableName) + @"\b(?:(?!OPTION)[^;])*)(;)",
            RegexOptions.IgnoreCase | RegexOptions.Singleline);
        var forUnknown = VerifierRegex.Create(@",\s*OPTIMIZE\s+FOR\s+UNKNOWN", RegexOptions.IgnoreCase);
        return new Perturbation(
            [],
            Difference.EstimatesChanged,
            static (_, _, _) => Task.FromResult(0),
            (connection, transaction, cancellationToken) => ModuleRecompiler.RecompileAsync(
                connection, transaction, finding.SourcePath, string.Empty, definition => forUnknown.IsMatch(definition) && VerifierRegex.Create(Regex.Escape(finding.VariableName) + @"\b(?=[^;]*OPTION)", RegexOptions.IgnoreCase).IsMatch(definition) ? forUnknown.Replace(definition, string.Empty, 1) : statement.Replace(definition, "$1 OPTION (RECOMPILE)$2", 1), cancellationToken),
            static _ => false,
            options: new PerturbationOptions(PlanCompiledInModule: true));
    }
}
