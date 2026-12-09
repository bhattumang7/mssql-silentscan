namespace SilentScan.Core.Reporting;

public static class RuleDocSite
{
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Major Code Smell", "S1075:URIs should not be hardcoded",
        Justification = "The published site root is a fixed, externally-resolvable fact, not an environment setting. Composing both public URLs from this single constant keeps them from diverging.")]
    private const string SiteRoot = "https://umangbhatt.in/mssql-silentscan";

    public const string IndexUrl = SiteRoot + "/rules.html";

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Major Code Smell", "S1075:URIs should not be hardcoded",
        Justification = "The public source repository is a fixed, externally-resolvable fact, not an environment setting.")]
    public const string SourceUrl = "https://github.com/bhattumang7/mssql-silentscan";

    private const string BaseUrl = SiteRoot + "/rules/";
    private const string SilentScanPrefix = "silentscan/";
    private const string MediumConfidenceSuffix = "/medium-confidence";
    private const string LowConfidenceSuffix = "/low-confidence";

    public static string BaseRuleId(string ruleId)
    {
        if (ruleId.EndsWith(MediumConfidenceSuffix, StringComparison.Ordinal))
        {
            return ruleId[..^MediumConfidenceSuffix.Length];
        }

        if (ruleId.EndsWith(LowConfidenceSuffix, StringComparison.Ordinal))
        {
            return ruleId[..^LowConfidenceSuffix.Length];
        }

        return ruleId;
    }

    public static string Slug(string ruleId)
    {
        var id = BaseRuleId(ruleId);
        var withoutPrefix = id.StartsWith(SilentScanPrefix, StringComparison.Ordinal) ? id[SilentScanPrefix.Length..] : id;
        return withoutPrefix.Replace('/', '-');
    }

    public static string Url(string ruleId) => $"{BaseUrl}{Slug(ruleId)}.html";

    public static string RelativePath(string ruleId) => $"rules/{Slug(ruleId)}.html";

    private static readonly HashSet<string> UppercaseWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "sql", "udf", "tvf", "fk", "cte", "dml", "ddl", "orm", "ansi", "ce", "rid", "id", "ci",
        "clr", "merge", "top", "like", "isnull", "coalesce", "iif", "having", "waitfor",
        "rls", "json", "openjson", "xml", "guid", "rbar", "psp", "null", "exec", "union", "distinct",
        "truncate", "format", "formatmessage", "dateadd", "isnumeric", "hashbytes", "regexp", "unistr",
        "str", "len", "rand", "charindex", "quotename", "todatetimeoffset", "replace", "replicate",
        "checksum", "holdlock", "choose", "power", "lag", "lead",
    };

    private static readonly (string[] Words, string Text)[] Phrases =
    [
        (["concat", "null", "yields", "null"], "CONCAT_NULL_YIELDS_NULL"),
        (["auto", "create", "statistics"], "AUTO_CREATE_STATISTICS"),
        (["auto", "update", "statistics"], "AUTO_UPDATE_STATISTICS"),
        (["auto", "close"], "AUTO_CLOSE"),
        (["ansi", "nulls"], "ANSI_NULLS"),
        (["ansi", "padding"], "ANSI_PADDING"),
        (["ansi", "warnings"], "ANSI_WARNINGS"),
        (["numeric", "roundabort"], "NUMERIC_ROUNDABORT"),
        (["quoted", "identifier"], "QUOTED_IDENTIFIER"),
        (["ignore", "dup", "key"], "IGNORE_DUP_KEY"),
        (["with", "result", "sets"], "WITH RESULT SETS"),
        (["for", "xml", "path"], "FOR XML PATH"),
        (["sp", "executesql"], "sp_executesql"),
        (["scope", "identity"], "SCOPE_IDENTITY"),
        (["string", "agg"], "STRING_AGG"),
        (["json", "value"], "JSON_VALUE"),
        (["json", "object"], "JSON_OBJECT"),
        (["json", "arrayagg"], "JSON_ARRAYAGG"),
        (["regexp", "replace"], "REGEXP_REPLACE"),
        (["insert", "exec"], "INSERT EXEC"),
        (["bulk", "insert"], "BULK INSERT"),
        (["order", "by"], "ORDER BY"),
        (["group", "by"], "GROUP BY"),
    ];

    public static string HumanizeTitle(string ruleId)
    {
        var id = BaseRuleId(ruleId);
        var lastSegment = id[(id.LastIndexOf('/') + 1)..];
        var words = lastSegment.Split('-', StringSplitOptions.RemoveEmptyEntries);
        var titled = new List<string>(words.Length);
        var index = 0;
        while (index < words.Length)
        {
            var phrase = Phrases.FirstOrDefault(p => StartsWithPhrase(words, index, p.Words));
            if (phrase.Words is not null)
            {
                titled.Add(phrase.Text);
                index += phrase.Words.Length;
                continue;
            }

            var word = words[index];
            titled.Add(UppercaseWords.Contains(word) ? word.ToUpperInvariant() : char.ToUpperInvariant(word[0]) + word[1..]);
            index++;
        }

        return string.Join(' ', titled);
    }

    private static bool StartsWithPhrase(string[] words, int index, string[] phrase) =>
        index + phrase.Length <= words.Length
        && phrase.Select((word, offset) => string.Equals(words[index + offset], word, StringComparison.OrdinalIgnoreCase)).All(match => match);

    public static string EncodeInline(string text)
    {
        var parts = text.Split('`');
        if (parts.Length % 2 == 0)
        {
            return System.Text.Encodings.Web.HtmlEncoder.Default.Encode(text);
        }

        var sb = new System.Text.StringBuilder();
        for (var i = 0; i < parts.Length; i++)
        {
            var encoded = System.Text.Encodings.Web.HtmlEncoder.Default.Encode(parts[i]);
            sb.Append(i % 2 == 1 ? "<code>" + encoded + "</code>" : encoded);
        }

        return sb.ToString();
    }
}
