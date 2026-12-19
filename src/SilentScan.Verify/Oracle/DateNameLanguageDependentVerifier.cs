using System.Text.RegularExpressions;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class DateNameLanguageDependentVerifier : RuleVerifier<ControlFlowRiskFinding>
{
    public override string RuleId => FindingRuleIds.ControlFlowRiskDateNameLanguageDependentRuleId;

    protected override Perturbation Describe(ControlFlowRiskFinding finding)
    {
        var header = VerifierRegex.Create(@"^(.*?\bAS\b)", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        Func<string, Func<string, string>> pinned = language => definition => header.Replace(definition, "${1} SET LANGUAGE " + language + ";", 1);
        return new Perturbation(
            [],
            Difference.ResultChanged,
            (connection, transaction, cancellationToken) => ModuleRecompiler.RecompileAsync(
                connection, transaction, finding.SourcePath, string.Empty, pinned("us_english"), cancellationToken),
            (connection, transaction, cancellationToken) => ModuleRecompiler.RecompileAsync(
                connection, transaction, finding.SourcePath, string.Empty,
                definition => definition.Replace("SET LANGUAGE us_english;", "SET LANGUAGE German;", StringComparison.Ordinal), cancellationToken),
            static _ => false);
    }
}
