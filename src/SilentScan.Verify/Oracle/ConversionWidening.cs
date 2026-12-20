using System.Text.RegularExpressions;

namespace SilentScan.Verify.Oracle;

[VerifierSupport]
internal static class ConversionWidening
{
    private const string UnspecifiedType = @"(\[?\b(?:n?varchar|n?char)\b\]?)(?!\s*\()";

    public static string WidenUnspecifiedLength(string definition, string conversion)
    {
        var head = conversion.EndsWith("CAST", StringComparison.Ordinal)
            ? @"(\b" + Regex.Escape(conversion) + @"\s*\((?:[^()']|'[^']*'|\((?:[^()']|'[^']*')*\))*?\bAS\s+)" + UnspecifiedType + @"(?=\s*\))"
            : @"(\b" + Regex.Escape(conversion) + @"\s*\(\s*)" + UnspecifiedType + @"(?=\s*,)";
        return VerifierRegex.Create(head, RegexOptions.IgnoreCase).Replace(definition, Widened);
    }

    public static string WidenDeclaredLength(string definition, string conversion)
    {
        const string sized = @"(\[?\b(?:n?varchar|n?char)\b\]?)\s*\(\s*\d+\s*\)";
        var head = conversion.EndsWith("CAST", StringComparison.Ordinal)
            ? @"(\b" + Regex.Escape(conversion) + @"\s*\((?:[^()']|'[^']*'|\((?:[^()']|'[^']*')*\))*?\bAS\s+)" + sized
            : @"(\b" + Regex.Escape(conversion) + @"\s*\(\s*)" + sized;
        return VerifierRegex.Create(head, RegexOptions.IgnoreCase).Replace(definition, Widened);
    }

    public static string WidenNumericOrTemporalVariable(string definition, string variable, Func<string, string> widen)
    {
        var declaration = VerifierRegex.Create(
            @"(\bDECLARE\s+" + Regex.Escape(variable) + @"\s+(?:AS\s+)?)(float|real|smallmoney|money|datetime)(?![\w])", RegexOptions.IgnoreCase);
        return declaration.Replace(definition, match => match.Groups[1].Value + widen(match.Groups[2].Value));
    }

    public static string WidenConcatVariable(string definition, string variable, Func<string, string> widen)
    {
        var escaped = Regex.Escape(variable);
        var directArgument = VerifierRegex.Create(
            @"\bCONCAT(?:_WS)?\s*\((?:(?:[^()']|'[^']*')*?,)?\s*" + escaped + @"\s*[,)]", RegexOptions.IgnoreCase);
        if (!directArgument.IsMatch(definition))
        {
            return definition;
        }

        return WidenNumericOrTemporalVariable(definition, variable, widen);
    }

    public static string WidenBoundedStringVariables(string definition, string target)
    {
        if (!VerifierRegex.Create(Regex.Escape(target) + @"(?!\w)", RegexOptions.IgnoreCase).IsMatch(definition))
        {
            return definition;
        }

        var declaration = VerifierRegex.Create(@"(@\w+\s+(?:AS\s+)?\[?n?var(?:char|binary)\]?)\s*\(\s*\d+\s*\)", RegexOptions.IgnoreCase);
        return declaration.Replace(definition, "$1(max)");
    }

    public static string CutQuotedArgument(string definition, string name)
    {
        var argument = VerifierRegex.Create(
            @"(\bQUOTENAME\s*\(\s*)((?:\[?\w+\]?\.)*\[?" + Regex.Escape(name) + @"\]?)(?=\s*[,)])", RegexOptions.IgnoreCase);
        return argument.Replace(definition, "$1LEFT($2, 128)");
    }

    private static string Widened(Match match) =>
        match.Groups[1].Value + (match.Groups[2].Value.Contains("var", StringComparison.OrdinalIgnoreCase)
            ? match.Groups[2].Value
            : match.Groups[2].Value.Replace("char", "varchar", StringComparison.OrdinalIgnoreCase)) + "(max)";
}
