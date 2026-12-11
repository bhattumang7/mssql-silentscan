using System.Text.RegularExpressions;

namespace SilentScan.Core.Common;

public static partial class SqlIdentifier
{
    [GeneratedRegex(@"^[A-Za-z_][A-Za-z0-9_]{0,127}$")]
    private static partial Regex SimpleIdentifierPattern();

    public static bool IsValidSimpleIdentifier(string identifier) =>
        SimpleIdentifierPattern().IsMatch(identifier);

    public static string Bracket(string identifier) =>
        $"[{identifier.Replace("]", "]]", StringComparison.Ordinal)}]";

    public static string BracketQualifiedName(string qualifiedName)
    {
        var parts = qualifiedName.Split('.', 2);
        return parts.Length == 2
            ? $"{Bracket(parts[0])}.{Bracket(parts[1])}"
            : Bracket(parts[0]);
    }
}
