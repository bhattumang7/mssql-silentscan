namespace SilentScan.Core.Common;

public static class SqlIdentifier
{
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
