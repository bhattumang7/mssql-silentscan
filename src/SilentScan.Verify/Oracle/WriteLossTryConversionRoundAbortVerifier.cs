using System.Text.RegularExpressions;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class WriteLossTryConversionRoundAbortVerifier : RuleVerifier<WriteLossFinding>
{
    public override string RuleId => FindingRuleIds.WriteLossTryConversionRoundAbortRuleId;

    protected override Perturbation Describe(WriteLossFinding finding)
    {
        var name = @"((?:\[?\w+\]?\.)*\[?" + Regex.Escape(finding.ColumnName) + @"(?![\w@])\]?)";
        var cast = VerifierRegex.Create(@"(\bTRY_CAST\s*\(\s*)" + name + @"(?=\s+AS\b)", RegexOptions.IgnoreCase);
        var convert = VerifierRegex.Create(@"(\bTRY_CONVERT\s*\(\s*[^,()]+(?:\([^()]*\))?\s*,\s*)" + name + @"(?=\s*[,)])", RegexOptions.IgnoreCase);
        const string ThroughFloat = "$1CAST($2 AS FLOAT)";
        return RewrittenModuleProbe.DescribeNullInPlaceOfAValue(
            finding.SourcePath, definition => convert.Replace(cast.Replace(definition, ThroughFloat), ThroughFloat));
    }
}
