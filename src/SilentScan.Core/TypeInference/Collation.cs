namespace SilentScan.Core.TypeInference;

public enum CollationSource
{
    ColumnExplicit,

    DatabaseDefaultFromDdl,

    DatabaseDefaultFromManifest,

    ExplicitCollateClause,
}

public sealed record Collation(string Name, CollationSource Source = CollationSource.ColumnExplicit)
{
    public int CoercibilityRank => Source switch
    {
        CollationSource.ExplicitCollateClause => 3,
        CollationSource.ColumnExplicit => 2,
        CollationSource.DatabaseDefaultFromDdl => 2,
        CollationSource.DatabaseDefaultFromManifest => 2,
        _ => 2,
    };

    public bool IsSqlFamily => Name.StartsWith("SQL_", StringComparison.OrdinalIgnoreCase);

    public bool IsWindowsFamily => !IsSqlFamily;

    public bool IsCaseSensitive =>
        Name.Contains("_CS_", StringComparison.OrdinalIgnoreCase)
        || Name.EndsWith("_BIN", StringComparison.OrdinalIgnoreCase)
        || Name.Contains("_BIN_", StringComparison.OrdinalIgnoreCase)
        || Name.Contains("_BIN2", StringComparison.OrdinalIgnoreCase);

    public bool IsBinary =>
        Name.EndsWith("_BIN", StringComparison.OrdinalIgnoreCase)
        || Name.Contains("_BIN_", StringComparison.OrdinalIgnoreCase)
        || Name.Contains("_BIN2", StringComparison.OrdinalIgnoreCase);

    public bool IsAccentInsensitive =>
        Name.EndsWith("_AI", StringComparison.OrdinalIgnoreCase)
        || Name.Contains("_AI_", StringComparison.OrdinalIgnoreCase);

    public bool GuaranteesDistinctLiteralsAreUnequal =>
        Name.EndsWith("_BIN", StringComparison.OrdinalIgnoreCase)
        || Name.Contains("_BIN2", StringComparison.OrdinalIgnoreCase);

    public bool GuaranteesDistinctAsciiLiteralsAreUnequal =>
        (Name.StartsWith("Latin1_General_", StringComparison.OrdinalIgnoreCase)
            || Name.StartsWith("SQL_Latin1_General_", StringComparison.OrdinalIgnoreCase))
        && Name.Contains("_CS_AS", StringComparison.OrdinalIgnoreCase);

    public bool IsUtf8 => Name.EndsWith("_UTF8", StringComparison.OrdinalIgnoreCase);

    public bool IsSupplementaryCharacterAware =>
        Name.EndsWith("_SC", StringComparison.OrdinalIgnoreCase)
        || Name.Contains("_SC_", StringComparison.OrdinalIgnoreCase);

    public bool EqualsForType(Collation other, bool isUnicode)
    {
        if (!isUnicode)
        {
            return string.Equals(Name, other.Name, StringComparison.OrdinalIgnoreCase);
        }

        return string.Equals(StripUtf8(Name), StripUtf8(other.Name), StringComparison.OrdinalIgnoreCase);
    }

    public bool KeepsSeekWhenComparedUnder(Collation applied) =>
        IsWindowsFamily && applied is { IsBinary: false }
        && string.Equals(StripUtf8(Name), MostInsensitiveForm(StripUtf8(applied.Name)), StringComparison.OrdinalIgnoreCase);

    private static string StripUtf8(string name) =>
        name.EndsWith("_UTF8", StringComparison.OrdinalIgnoreCase) ? name[..^5] : name;

    private static string MostInsensitiveForm(string name) =>
        string.Join('_', name.ToUpperInvariant().Split('_')
            .Where(part => part is not ("SQL" or "KS" or "WS") && !IsSqlCodePageSegment(part))
            .Select(part => part switch
            {
                "CS" => "CI",
                "AS" => "AI",
                _ => part,
            }));

    private static bool IsSqlCodePageSegment(string part) =>
        part.Length > 2
        && part.StartsWith("CP", StringComparison.Ordinal)
        && part.AsSpan(2).IndexOfAnyExceptInRange('0', '9') < 0;

    public static StringComparer IdentifierComparer(Collation? collation) =>
        collation is { IsCaseSensitive: true } ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
}
