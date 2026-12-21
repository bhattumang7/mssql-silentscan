namespace SilentScan.Core.TypeInference;

public enum CollationSource
{
    CoercibleDefault,

    ColumnExplicit,

    DatabaseDefaultFromDdl,

    DatabaseDefaultFromManifest,

    ExplicitCollateClause,
}

public sealed record Collation(string Name, CollationSource Source = CollationSource.ColumnExplicit)
{
    public int CoercibilityRank => Source switch
    {
        CollationSource.ExplicitCollateClause => 4,
        CollationSource.ColumnExplicit => 2,
        CollationSource.DatabaseDefaultFromDdl => 2,
        CollationSource.DatabaseDefaultFromManifest => 2,
        CollationSource.CoercibleDefault => 1,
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

    public bool IsLatin1General =>
        Name.StartsWith("Latin1_General_", StringComparison.OrdinalIgnoreCase)
        || Name.StartsWith("SQL_Latin1_General_", StringComparison.OrdinalIgnoreCase);

    public bool GuaranteesDistinctAsciiLiteralsAreUnequal =>
        IsLatin1General && Name.Contains("_CS_AS", StringComparison.OrdinalIgnoreCase);

    public int SortVersion
    {
        get
        {
            if (IsSqlFamily)
            {
                return 80;
            }

            foreach (var part in Name.Split('_'))
            {
                switch (part)
                {
                    case "90":
                        return 90;
                    case "100":
                        return 100;
                    case "140":
                        return 140;
                    case "160":
                        return 160;
                }
            }

            return 80;
        }
    }

    public bool IsUtf8 => Name.EndsWith("_UTF8", StringComparison.OrdinalIgnoreCase);

    public bool IsSupplementaryCharacterAware =>
        Name.EndsWith("_SC", StringComparison.OrdinalIgnoreCase)
        || Name.Contains("_SC_", StringComparison.OrdinalIgnoreCase);

    public bool IsVariationSelectorAware =>
        Name.EndsWith("_VSS", StringComparison.OrdinalIgnoreCase)
        || Name.Contains("_VSS_", StringComparison.OrdinalIgnoreCase);

    public int NonUnicodeSliceOrCaseFactor
    {
        get
        {
            if (IsUtf8)
            {
                return 8;
            }

            return CollationCodePageCatalog.TryGetCodePage(Name) is 932 or 936 or 949 or 950 ? 2 : 1;
        }
    }

    public int UnicodeSliceFactor
    {
        get
        {
            if (IsVariationSelectorAware || (!IsBinary && SortVersion == 140))
            {
                return 4;
            }

            return IsSupplementaryCharacterAware ? 2 : 1;
        }
    }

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
        && IsUtf8 == applied.IsUtf8
        && string.Equals(StripUtf8(Name), MostInsensitiveForm(StripUtf8(applied.Name)), StringComparison.OrdinalIgnoreCase);

    private static string StripUtf8(string name) =>
        name.EndsWith("_UTF8", StringComparison.OrdinalIgnoreCase) ? name[..^5] : name;

    private const string DefaultLatinFamily = "Latin1_General_CI_AI";

    private const string FinnishSwedishFamily = "Finnish_Swedish_CI_AI";

    private static readonly Dictionary<string, string> SqlCollationMostInsensitiveWindowsForm = new(StringComparer.OrdinalIgnoreCase)
    {
        ["SQL_1xCompat_CP850_CI_AS"] = DefaultLatinFamily,
        ["SQL_AltDiction_CP850_CI_AI"] = DefaultLatinFamily,
        ["SQL_AltDiction_CP850_CI_AS"] = DefaultLatinFamily,
        ["SQL_AltDiction_CP850_CS_AS"] = DefaultLatinFamily,
        ["SQL_AltDiction_Pref_CP850_CI_AS"] = DefaultLatinFamily,
        ["SQL_AltDiction2_CP1253_CS_AS"] = DefaultLatinFamily,
        ["SQL_Croatian_CP1250_CI_AS"] = "Croatian_CI_AI",
        ["SQL_Croatian_CP1250_CS_AS"] = "Croatian_CI_AI",
        ["SQL_Czech_CP1250_CI_AS"] = "Czech_CI_AI",
        ["SQL_Czech_CP1250_CS_AS"] = "Czech_CI_AI",
        ["SQL_Danish_Pref_CP1_CI_AS"] = "Danish_Norwegian_CI_AI",
        ["SQL_EBCDIC037_CP1_CS_AS"] = DefaultLatinFamily,
        ["SQL_EBCDIC1141_CP1_CS_AS"] = "German_PhoneBook_CI_AI",
        ["SQL_EBCDIC273_CP1_CS_AS"] = "German_PhoneBook_CI_AI",
        ["SQL_EBCDIC277_2_CP1_CS_AS"] = "Danish_Norwegian_CI_AI",
        ["SQL_EBCDIC277_CP1_CS_AS"] = "Danish_Norwegian_CI_AI",
        ["SQL_EBCDIC278_CP1_CS_AS"] = FinnishSwedishFamily,
        ["SQL_EBCDIC280_CP1_CS_AS"] = DefaultLatinFamily,
        ["SQL_EBCDIC284_CP1_CS_AS"] = "Modern_Spanish_CI_AI",
        ["SQL_EBCDIC285_CP1_CS_AS"] = DefaultLatinFamily,
        ["SQL_EBCDIC297_CP1_CS_AS"] = "French_CI_AI",
        ["SQL_Estonian_CP1257_CI_AS"] = "Estonian_CI_AI",
        ["SQL_Estonian_CP1257_CS_AS"] = "Estonian_CI_AI",
        ["SQL_Hungarian_CP1250_CI_AS"] = "Hungarian_CI_AI",
        ["SQL_Hungarian_CP1250_CS_AS"] = "Hungarian_CI_AI",
        ["SQL_Icelandic_Pref_CP1_CI_AS"] = "Icelandic_CI_AI",
        ["SQL_Latin1_General_CP1_CI_AI"] = DefaultLatinFamily,
        ["SQL_Latin1_General_CP1_CI_AS"] = DefaultLatinFamily,
        ["SQL_Latin1_General_CP1_CS_AS"] = DefaultLatinFamily,
        ["SQL_Latin1_General_CP1250_CI_AS"] = DefaultLatinFamily,
        ["SQL_Latin1_General_CP1250_CS_AS"] = DefaultLatinFamily,
        ["SQL_Latin1_General_CP1251_CI_AS"] = DefaultLatinFamily,
        ["SQL_Latin1_General_CP1251_CS_AS"] = DefaultLatinFamily,
        ["SQL_Latin1_General_CP1253_CI_AI"] = DefaultLatinFamily,
        ["SQL_Latin1_General_CP1253_CI_AS"] = DefaultLatinFamily,
        ["SQL_Latin1_General_CP1253_CS_AS"] = DefaultLatinFamily,
        ["SQL_Latin1_General_CP1254_CI_AS"] = "Turkish_CI_AI",
        ["SQL_Latin1_General_CP1254_CS_AS"] = "Turkish_CI_AI",
        ["SQL_Latin1_General_CP1255_CI_AS"] = DefaultLatinFamily,
        ["SQL_Latin1_General_CP1255_CS_AS"] = DefaultLatinFamily,
        ["SQL_Latin1_General_CP1256_CI_AS"] = DefaultLatinFamily,
        ["SQL_Latin1_General_CP1256_CS_AS"] = DefaultLatinFamily,
        ["SQL_Latin1_General_CP1257_CI_AS"] = DefaultLatinFamily,
        ["SQL_Latin1_General_CP1257_CS_AS"] = DefaultLatinFamily,
        ["SQL_Latin1_General_CP437_CI_AI"] = DefaultLatinFamily,
        ["SQL_Latin1_General_CP437_CI_AS"] = DefaultLatinFamily,
        ["SQL_Latin1_General_CP437_CS_AS"] = DefaultLatinFamily,
        ["SQL_Latin1_General_CP850_CI_AI"] = DefaultLatinFamily,
        ["SQL_Latin1_General_CP850_CI_AS"] = DefaultLatinFamily,
        ["SQL_Latin1_General_CP850_CS_AS"] = DefaultLatinFamily,
        ["SQL_Latin1_General_Pref_CP1_CI_AS"] = DefaultLatinFamily,
        ["SQL_Latin1_General_Pref_CP437_CI_AS"] = DefaultLatinFamily,
        ["SQL_Latin1_General_Pref_CP850_CI_AS"] = DefaultLatinFamily,
        ["SQL_Latvian_CP1257_CI_AS"] = "Latvian_CI_AI",
        ["SQL_Latvian_CP1257_CS_AS"] = "Latvian_CI_AI",
        ["SQL_Lithuanian_CP1257_CI_AS"] = "Lithuanian_CI_AI",
        ["SQL_Lithuanian_CP1257_CS_AS"] = "Lithuanian_CI_AI",
        ["SQL_MixDiction_CP1253_CS_AS"] = DefaultLatinFamily,
        ["SQL_Polish_CP1250_CI_AS"] = "Polish_CI_AI",
        ["SQL_Polish_CP1250_CS_AS"] = "Polish_CI_AI",
        ["SQL_Romanian_CP1250_CI_AS"] = "Romanian_CI_AI",
        ["SQL_Romanian_CP1250_CS_AS"] = "Romanian_CI_AI",
        ["SQL_Scandinavian_CP850_CI_AS"] = FinnishSwedishFamily,
        ["SQL_Scandinavian_CP850_CS_AS"] = FinnishSwedishFamily,
        ["SQL_Scandinavian_Pref_CP850_CI_AS"] = FinnishSwedishFamily,
        ["SQL_Slovak_CP1250_CI_AS"] = "Slovak_CI_AI",
        ["SQL_Slovak_CP1250_CS_AS"] = "Slovak_CI_AI",
        ["SQL_Slovenian_CP1250_CI_AS"] = "Slovenian_CI_AI",
        ["SQL_Slovenian_CP1250_CS_AS"] = "Slovenian_CI_AI",
        ["SQL_SwedishPhone_Pref_CP1_CI_AS"] = FinnishSwedishFamily,
        ["SQL_SwedishStd_Pref_CP1_CI_AS"] = FinnishSwedishFamily,
        ["SQL_Ukrainian_CP1251_CI_AS"] = "Ukrainian_CI_AI",
        ["SQL_Ukrainian_CP1251_CS_AS"] = "Ukrainian_CI_AI",
    };

    private static string MostInsensitiveForm(string name)
    {
        if (SqlCollationMostInsensitiveWindowsForm.TryGetValue(name, out var mapped))
        {
            return mapped;
        }

        return string.Join('_', name.ToUpperInvariant().Split('_')
            .Where(part => part is not ("SQL" or "KS" or "WS") && !IsSqlCodePageSegment(part))
            .Select(part => part switch
            {
                "CS" => "CI",
                "AS" => "AI",
                _ => part,
            }));
    }

    private static bool IsSqlCodePageSegment(string part) =>
        part.Length > 2
        && part.StartsWith("CP", StringComparison.Ordinal)
        && part.AsSpan(2).IndexOfAnyExceptInRange('0', '9') < 0;

    public static StringComparer IdentifierComparer(Collation? collation) =>
        collation is { IsCaseSensitive: true } ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase;
}
