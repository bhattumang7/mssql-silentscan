using System.Text.RegularExpressions;

namespace SilentScan.Verify.Oracle;

[VerifierSupport]
internal static class ForcedSerialStatementClaims
{
    private const string NameEdgeBefore = @"(?<![\w@$#])";

    private const string NameEdgeAfter = @"(?![\w@$#])";

    public static Func<string, bool> TouchesTableVariableOrItsTemporaryTable(string variable)
    {
        var modifies = VerifierRegex.Create(NameEdgeBefore + @"(?:INSERT|UPDATE|DELETE|MERGE)" + NameEdgeAfter, RegexOptions.IgnoreCase);
        var names = VerifierRegex.Create(
            NameEdgeBefore + "(?:" + Regex.Escape(variable) + "|" + Regex.Escape("#" + variable[1..]) + ")" + NameEdgeAfter,
            RegexOptions.IgnoreCase);
        return text => modifies.IsMatch(text) && names.IsMatch(text);
    }

    public static Func<string, bool> CarriesOutputClause(string clause)
    {
        var carries = VerifierRegex.Create(ClausePattern(clause), RegexOptions.IgnoreCase);
        return carries.IsMatch;
    }

    public static Func<string, string> WithoutOutputClause(string clause)
    {
        var returned = VerifierRegex.Create(ClausePattern(clause) + @"(?!\s+INTO\b)", RegexOptions.IgnoreCase);
        return text => returned.Replace(text, string.Empty, 1);
    }

    public static string ClausePattern(string clause) =>
        NameEdgeBefore + string.Join(@"\s+", clause.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Select(Regex.Escape)) + NameEdgeAfter;
}
