using System.Text.RegularExpressions;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;

namespace SilentScan.Verify.Oracle;

public sealed class WriteLossFormatMessageVerifier : RuleVerifier<WriteLossFinding>
{
    private static readonly Regex Placeholder = VerifierRegex.Create(@"%(?:\.(\d{1,4}))?s", RegexOptions.None);

    public override string RuleId => FindingRuleIds.WriteLossFormatMessageRuleId;

    protected override Perturbation Describe(WriteLossFinding finding)
    {
        var call = VerifierRegex.Create(
            @"\bFORMATMESSAGE\s*\(\s*N?'((?:[^']|'')*)'\s*,\s*(" + Regex.Escape(finding.ColumnName) + @")\s*\)", RegexOptions.IgnoreCase);
        return RewrittenModuleProbe.Describe(finding.SourcePath, definition => call.Replace(definition, match => Untruncated(match, match.Groups[1].Value, match.Groups[2].Value)));
    }

    private static string Untruncated(Match call, string format, string argument)
    {
        var placeholders = Placeholder.Matches(format);
        if (format.Count(c => c == '%') != placeholders.Count || placeholders.Count > 1)
        {
            return call.Value;
        }

        if (placeholders.Count == 0)
        {
            return $"N'{format}'";
        }

        var placeholder = placeholders[0];
        var value = $"CONVERT(NVARCHAR(MAX), {argument})";
        if (placeholder.Groups[1].Success)
        {
            value = $"LEFT({value}, {placeholder.Groups[1].Value})";
        }

        return $"CONCAT(CONVERT(NVARCHAR(MAX), N'{format[..placeholder.Index]}'), {value}, CONVERT(NVARCHAR(MAX), N'{format[(placeholder.Index + placeholder.Length)..]}'))";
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
