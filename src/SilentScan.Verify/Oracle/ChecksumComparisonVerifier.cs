using System.Text.RegularExpressions;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class ChecksumComparisonVerifier : RuleVerifier<QueryAntiPatternFinding>
{
    public override string RuleId => FindingRuleIds.QueryAntiPatternChecksumComparisonRuleId;

    protected override Perturbation Describe(QueryAntiPatternFinding finding)
    {
        var call = VerifierRegex.Create(@"\b(?:BINARY_)?CHECKSUM\s*\(\s*([^(),]+?)\s*\)", RegexOptions.IgnoreCase);
        return RewrittenModuleProbe.Describe(finding.SourcePath, definition => call.Replace(definition, "$1"));
    }
}
