using System.Text.RegularExpressions;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class DateFirstDependentWeekFunctionVerifier : RuleVerifier<DateFirstDependentWeekFunctionFinding>
{
    public override string RuleId => FindingRuleIds.DateFirstDependentWeekFunctionRuleId;

    protected override Perturbation Describe(DateFirstDependentWeekFunctionFinding finding)
    {
        var header = VerifierRegex.Create(@"^(.*?\bAS\b)", RegexOptions.IgnoreCase | RegexOptions.Singleline);
        Func<string, Func<string, string>> pinned = setting => definition => header.Replace(definition, "${1} " + setting + ";", 1);
        return new Perturbation(
            [],
            Difference.ResultChanged,
            (connection, transaction, cancellationToken) => ModuleRecompiler.RecompileAsync(
                connection, transaction, finding.SourcePath, string.Empty, pinned("SET DATEFIRST 7"), cancellationToken),
            (connection, transaction, cancellationToken) => ModuleRecompiler.RecompileAsync(
                connection, transaction, finding.SourcePath, string.Empty, definition => header.Replace(definition, "${1} SET DATEFIRST 1;", 1).Replace("AS SET DATEFIRST 1; SET DATEFIRST 7;", "AS SET DATEFIRST 1;", StringComparison.Ordinal), cancellationToken),
            static _ => false);
    }
}
