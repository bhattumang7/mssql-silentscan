using System.Text.RegularExpressions;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class DateTimeEqualityVerifier : RuleVerifier<DateTimeEqualityFinding>
{
    public override string RuleId => FindingRuleIds.DateTimeEqualityRuleId;

    protected override Perturbation Describe(DateTimeEqualityFinding finding)
    {
        if (finding.Advisory)
        {
            return CompatibilityLevelProbe.Describe(finding.DatabaseLevel, advisory: true, finding.FinerOperand);
        }

        var name = Regex.Escape(finding.FinerOperand);
        var operand = VerifierRegex.Create(
            @"(?<=(?:=|<>|!=)\s*)" + name + @"(?![\w@.(])|(?<![\w@.])" + name + @"(?=\s*(?:=|<>|!=))", RegexOptions.IgnoreCase);
        return RewrittenModuleProbe.Describe(
            finding.SourcePath, definition => operand.Replace(definition, match => $"CAST({match.Value} AS datetime)"));
    }
}
