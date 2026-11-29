using System.Text.RegularExpressions;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class WriteLossFormatMessageVerifier : RuleVerifier<WriteLossFinding>
{
    public override string RuleId => FindingRuleIds.WriteLossFormatMessageRuleId;

    protected override Perturbation Describe(WriteLossFinding finding)
    {
        var call = VerifierRegex.Create(
            @"\bFORMATMESSAGE\s*\(\s*N?'(?:[^']|'')*'\s*,\s*(" + Regex.Escape(finding.ColumnName) + @")\s*\)", RegexOptions.IgnoreCase);
        return RewrittenModuleProbe.Describe(finding.SourcePath, definition => call.Replace(definition, "CONVERT(NVARCHAR(MAX), $1)"));
    }
}

public sealed class WriteLossJsonValueVerifier : RuleVerifier<WriteLossFinding>
{
    public override string RuleId => FindingRuleIds.WriteLossJsonValueNullRuleId;

    protected override Perturbation Describe(WriteLossFinding finding)
    {
        var call = VerifierRegex.Create(
            @"\bJSON_VALUE\s*\(\s*(" + Regex.Escape(finding.ColumnName) + @")\s*,\s*('(?:[^']|'')*')\s*\)", RegexOptions.IgnoreCase);
        return RewrittenModuleProbe.Describe(
            finding.SourcePath,
            definition => call.Replace(definition, "(SELECT [v] FROM OPENJSON($1) WITH ([v] NVARCHAR(MAX) $2))"));
    }
}

public sealed class WriteLossOpenJsonVerifier : RuleVerifier<WriteLossFinding>
{
    public override string RuleId => FindingRuleIds.WriteLossOpenJsonRuleId;

    protected override Perturbation Describe(WriteLossFinding finding)
    {
        var source = VerifierRegex.Create(@"\bOPENJSON\s*\(\s*" + Regex.Escape(finding.ColumnName) + @"(?![\w@])", RegexOptions.IgnoreCase);
        var bounded = VerifierRegex.Create(@"(\bWITH\s*\([^;]*?\b(n?varchar))\s*\(\s*\d+\s*\)", RegexOptions.IgnoreCase);
        return RewrittenModuleProbe.Describe(
            finding.SourcePath, definition => source.IsMatch(definition) ? bounded.Replace(definition, "$1(max)") : definition);
    }
}

public sealed class WriteLossMoneyDivisionVerifier : RuleVerifier<WriteLossFinding>
{
    public override string RuleId => FindingRuleIds.WriteLossMoneyDivisionRuleId;

    protected override Perturbation Describe(WriteLossFinding finding)
    {
        var dividend = VerifierRegex.Create(
            @"(?<![\w@.])(" + Regex.Escape(finding.ColumnName) + @")(?=\s*/)", RegexOptions.IgnoreCase);
        return RewrittenModuleProbe.Describe(finding.SourcePath, definition => dividend.Replace(definition, "CONVERT(DECIMAL(19,6), $1)"));
    }
}
