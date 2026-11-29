using System.Text.RegularExpressions;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class WriteLossDateAddFractionVerifier : RuleVerifier<WriteLossFinding>
{
    public override string RuleId => FindingRuleIds.WriteLossDateAddFractionRuleId;

    protected override Perturbation Describe(WriteLossFinding finding)
    {
        var call = VerifierRegex.Create(
            @"\bDATEADD\s*\(\s*(day|dd|d|hour|hh|minute|mi|n)\s*,\s*(" + Regex.Escape(finding.ColumnName) + @")\s*,", RegexOptions.IgnoreCase);
        return RewrittenModuleProbe.Describe(
            finding.SourcePath,
            definition => call.Replace(definition, match =>
            {
                var seconds = match.Groups[1].Value.ToUpperInvariant() switch
                {
                    "DAY" or "DD" or "D" => "86400",
                    "HOUR" or "HH" => "3600",
                    _ => "60",
                };
                return $"DATEADD(second, CONVERT(float, {match.Groups[2].Value}) * {seconds},";
            }));
    }
}

public sealed class WriteLossDateAddNoEffectVerifier : RuleVerifier<WriteLossFinding>
{
    public override string RuleId => FindingRuleIds.WriteLossDateAddNoEffectRuleId;

    protected override Perturbation Describe(WriteLossFinding finding)
    {
        var call = VerifierRegex.Create(
            @"(\bDATEADD\s*\(\s*\w+\s*,\s*-?\s*\d+\s*,\s*)(" + Regex.Escape(finding.ColumnName) + @")\s*\)", RegexOptions.IgnoreCase);
        return RewrittenModuleProbe.Describe(finding.SourcePath, definition => call.Replace(definition, "$1CONVERT(DATETIME2(7), $2))"));
    }
}

public sealed class WriteLossDecimalScaleVerifier : RuleVerifier<WriteLossFinding>
{
    public override string RuleId => FindingRuleIds.WriteLossDecimalScaleRuleId;

    protected override Perturbation Describe(WriteLossFinding finding)
    {
        var use = VerifierRegex.Create(@"(?<![\w@])" + Regex.Escape(finding.ColumnName) + @"(?![\w@])", RegexOptions.IgnoreCase);
        var wide = VerifierRegex.Create(@"\b(decimal|numeric)\s*\(\s*38\s*,", RegexOptions.IgnoreCase);
        return RewrittenModuleProbe.Describe(
            finding.SourcePath, definition => use.IsMatch(definition) ? wide.Replace(definition, "$1(18,") : definition);
    }
}
