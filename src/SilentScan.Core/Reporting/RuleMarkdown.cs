using System.Text;

namespace SilentScan.Core.Reporting;

internal static class RuleMarkdown
{
    private const string BackslashEscaped = "\\`*_[]|~$";

    public static string Text(string text)
    {
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            AppendEscaped(sb, text, i);
        }

        return sb.ToString();
    }

    public static string Inline(string text)
    {
        var parts = Unwrap(text).Split('`');
        if (parts.Length % 2 == 0)
        {
            return EscapeLineStart(Text(string.Join('`', parts)));
        }

        var sb = new StringBuilder();
        for (var i = 0; i < parts.Length; i++)
        {
            sb.Append(i % 2 == 1 ? CodeSpan(parts[i]) : Text(parts[i]));
        }

        return EscapeLineStart(sb.ToString());
    }

    public static string CodeSpan(string code) => code.Length == 0 ? string.Empty : "`" + code + "`";

    public static void AppendBlock(StringBuilder sb, string block) => sb.Append(block).Append("\n\n");

    public static void AppendFrontMatter(StringBuilder sb, string title, string description) =>
        AppendBlock(sb, $"---\ntitle: {Quoted(title)}\ndescription: {Quoted(Entities(description))}\n---");

    public static void AppendSql(StringBuilder sb, string sql)
    {
        var length = 3;
        while (sql.Contains(new string('`', length), StringComparison.Ordinal))
        {
            length++;
        }

        var fence = new string('`', length);

        AppendBlock(sb, $"{fence}sql\n{sql.Trim()}\n{fence}");
    }

    public static string Anchor(string id) => $"<a id=\"{id}\"></a>";

    private static string Entities(string value) =>
        value.Replace("&", "&amp;", StringComparison.Ordinal).Replace("<", "&lt;", StringComparison.Ordinal).Replace(">", "&gt;", StringComparison.Ordinal);

    private static string Unwrap(string text) =>
        string.Join(' ', text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    private static string Quoted(string value) =>
        "\"" + value.Replace("\\", "\\\\", StringComparison.Ordinal).Replace("\"", "\\\"", StringComparison.Ordinal) + "\"";

    private static void AppendEscaped(StringBuilder sb, string text, int index)
    {
        var c = text[index];
        switch (c)
        {
            case '&':
                sb.Append("&amp;");
                break;
            case '<':
                sb.Append("&lt;");
                break;
            case '>':
                sb.Append("&gt;");
                break;
            case '{':
                sb.Append("&#123;");
                break;
            case '-' when index > 0 && text[index - 1] == '-':
                sb.Append("\\-");
                break;
            default:
                if (BackslashEscaped.Contains(c, StringComparison.Ordinal))
                {
                    sb.Append('\\');
                }

                sb.Append(c);
                break;
        }
    }

    private static string EscapeLineStart(string line)
    {
        if (line.Length == 0)
        {
            return line;
        }

        if (line[0] is '#' or '+' or '-' or '=' or ':')
        {
            return "\\" + line;
        }

        var digits = line.TakeWhile(char.IsAsciiDigit).Count();
        return digits > 0 && digits < line.Length && line[digits] is '.' or ')'
            ? line.Insert(digits, "\\")
            : line;
    }
}
