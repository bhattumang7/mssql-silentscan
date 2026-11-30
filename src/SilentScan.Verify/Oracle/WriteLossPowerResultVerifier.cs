using System.Text.RegularExpressions;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class WriteLossPowerResultVerifier : RuleVerifier<WriteLossFinding>
{
    public override string RuleId => FindingRuleIds.WriteLossPowerResultRuleId;

    protected override Perturbation Describe(WriteLossFinding finding)
    {
        var call = VerifierRegex.Create(
            @"(\bPOWER\s*\(\s*)(" + Regex.Escape(finding.ColumnName) + @")\s*,", RegexOptions.IgnoreCase);
        return RewrittenModuleProbe.Describe(finding.SourcePath, definition => call.Replace(definition, "$1CAST($2 AS float),"));
    }
}
