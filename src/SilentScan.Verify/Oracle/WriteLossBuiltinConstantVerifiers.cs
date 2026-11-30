using System.Text.RegularExpressions;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class WriteLossShiftClearsAllBitsVerifier : RuleVerifier<WriteLossFinding>
{
    public override string RuleId => FindingRuleIds.WriteLossShiftClearsAllBitsRuleId;

    protected override Perturbation Describe(WriteLossFinding finding)
    {
        var name = Regex.Escape(finding.ColumnName);
        var shift = VerifierRegex.Create(
            @"\b(?:LEFT_SHIFT|RIGHT_SHIFT)\s*\(\s*" + name + @"\s*,\s*-?\s*\d+\s*\)|(?<![\w@.])" + name + @"\s*(?:<<|>>)\s*-?\s*\d+",
            RegexOptions.IgnoreCase);
        return RewrittenModuleProbe.DescribeConstant(finding.SourcePath, shift, "= 0");
    }
}

public sealed class WriteLossCharacterCodeNullVerifier : RuleVerifier<WriteLossFinding>
{
    public override string RuleId => FindingRuleIds.WriteLossCharacterCodeNullRuleId;

    protected override Perturbation Describe(WriteLossFinding finding)
    {
        var call = VerifierRegex.Create(
            @"\bN?CHAR\s*\(\s*" + Regex.Escape(finding.ColumnName) + @"\s*\)", RegexOptions.IgnoreCase);
        return RewrittenModuleProbe.DescribeConstant(finding.SourcePath, call, "IS NULL");
    }
}
