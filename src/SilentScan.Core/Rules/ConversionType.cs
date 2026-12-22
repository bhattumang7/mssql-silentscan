using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Rules;

internal enum CollationSort
{
    Windows,
    Binary1,
    Binary2,
    Other,
}

internal readonly record struct ConversionType(int Ordinal, int? CbMax, bool IsMax, int? Precision, int? Scale, Collation? Collation)
{
    private const int MaxCharactersOfWideString = 4000;

    private const int DefaultFractionalSeconds = 7;

    private const int LargeObjectBoundedBytes = 0x1fa4;

    internal bool IsLargeObject => IsMax || ConversionTables.IsLargeObject(Ordinal);

    internal int? BoundedCbMax => IsLargeObject ? LargeObjectBoundedBytes : CbMax;

    internal bool IsLimitedString => ConversionTables.IsString(Ordinal) && !IsMax;

    internal bool IsLimitedWideString => ConversionTables.IsWideString(Ordinal) && !IsMax;

    internal bool IsCharacter => ConversionTables.IsString(Ordinal) || ConversionTables.IsWideString(Ordinal);

    internal CollationSort Sort => Collation is null ? CollationSort.Other : SortOf(Collation, ConversionTables.IsWideString(Ordinal));

    internal static int? OrdinalOf(SqlTypeCategory category) => category switch
    {
        SqlTypeCategory.SmallInt => ConversionTables.Smallint,
        SqlTypeCategory.Int => ConversionTables.Int,
        SqlTypeCategory.Real => ConversionTables.Real,
        SqlTypeCategory.Float => ConversionTables.Float,
        SqlTypeCategory.Money => ConversionTables.Money,
        SqlTypeCategory.Bit => ConversionTables.Bit,
        SqlTypeCategory.TinyInt => ConversionTables.Tinyint,
        SqlTypeCategory.BigInt => ConversionTables.Bigint,
        SqlTypeCategory.UniqueIdentifier => ConversionTables.UniqueIdentifier,
        SqlTypeCategory.Decimal => ConversionTables.Decimal,
        SqlTypeCategory.Binary => ConversionTables.Binary,
        SqlTypeCategory.Char => ConversionTables.Char,
        SqlTypeCategory.NChar => ConversionTables.NChar,
        SqlTypeCategory.VarBinary => ConversionTables.VarBinary,
        SqlTypeCategory.VarChar => ConversionTables.VarChar,
        SqlTypeCategory.NVarChar => ConversionTables.NVarChar,
        SqlTypeCategory.DateTime => ConversionTables.DateTime,
        SqlTypeCategory.SmallDateTime => ConversionTables.SmallDateTime,
        SqlTypeCategory.SmallMoney => ConversionTables.SmallMoney,
        SqlTypeCategory.Timestamp => ConversionTables.Timestamp,
        SqlTypeCategory.Text => ConversionTables.Text,
        SqlTypeCategory.Image => ConversionTables.Image,
        SqlTypeCategory.NText => ConversionTables.NText,
        SqlTypeCategory.SqlVariant => ConversionTables.SqlVariant,
        SqlTypeCategory.UserDefined => ConversionTables.UserDefined,
        SqlTypeCategory.Xml => ConversionTables.Xml,
        SqlTypeCategory.Date => ConversionTables.Date,
        SqlTypeCategory.Time => ConversionTables.Time,
        SqlTypeCategory.DateTime2 => ConversionTables.DateTime2,
        SqlTypeCategory.DateTimeOffset => ConversionTables.DateTimeOffset,
        SqlTypeCategory.Json => ConversionTables.Json,
        _ => null,
    };

    internal static ConversionType? From(SqlType type, bool unknownLengthIsEmpty = false)
    {
        if (OrdinalOf(type.Category) is not { } ordinal)
        {
            return null;
        }

        var (precision, scale) = FixedFacets(ordinal);
        return new ConversionType(
            ordinal,
            CbMaxOf(type, ordinal, unknownLengthIsEmpty),
            type.IsMax,
            precision ?? type.Precision,
            scale ?? VariableScale(type, ordinal),
            type.Collation);
    }

    internal ConversionType RetypedAs(int ordinal, Collation? collation)
    {
        var (precision, scale) = FixedFacets(ordinal);
        var characters = CharactersOf();
        if (ConversionTables.IsWideString(ordinal) && characters > MaxCharactersOfWideString)
        {
            characters = MaxCharactersOfWideString;
        }

        var cbMax = characters is { } count ? count * BytesPerCharacter(ordinal) : CbMax;
        return new ConversionType(ordinal, cbMax, IsMax, precision ?? Precision, scale ?? Scale, collation);
    }

    private int? CharactersOf()
    {
        if (CbMax is not { } bytes)
        {
            return null;
        }

        return bytes / BytesPerCharacter(Ordinal);
    }

    private static int BytesPerCharacter(int ordinal) => ConversionTables.IsWideString(ordinal) ? 2 : 1;

    private static CollationSort SortOf(Collation collation, bool wide)
    {
        if (collation.IsSqlFamily && collation.Name.EndsWith("_BIN2", StringComparison.OrdinalIgnoreCase))
        {
            return wide ? CollationSort.Binary2 : CollationSort.Binary1;
        }

        if (collation.Name.EndsWith("_BIN", StringComparison.OrdinalIgnoreCase))
        {
            return CollationSort.Binary1;
        }

        if (collation.IsSqlFamily)
        {
            return wide && !collation.IsBinary ? CollationSort.Windows : CollationSort.Other;
        }

        if (collation.Name.Contains("_BIN2", StringComparison.OrdinalIgnoreCase))
        {
            return CollationSort.Binary2;
        }

        return collation.IsBinary ? CollationSort.Other : CollationSort.Windows;
    }

    private static int? CbMaxOf(SqlType type, int ordinal, bool unknownLengthIsEmpty)
    {
        var carriesLength = ConversionTables.IsString(ordinal) || ConversionTables.IsWideString(ordinal) || ConversionTables.IsBinary(ordinal);
        if (type.IsMax || !carriesLength)
        {
            return null;
        }

        if (type.Length is { } length)
        {
            return length * BytesPerCharacter(ordinal);
        }

        return unknownLengthIsEmpty ? 0 : null;
    }

    private static int? VariableScale(SqlType type, int ordinal)
    {
        if (ConversionTables.IsVariableTime(ordinal))
        {
            return type.Scale ?? DefaultFractionalSeconds;
        }

        return ordinal == ConversionTables.Decimal ? type.Scale : null;
    }

    private static (int? Precision, int? Scale) FixedFacets(int ordinal) => ordinal switch
    {
        ConversionTables.Bit => (1, 0),
        ConversionTables.Tinyint => (3, 0),
        ConversionTables.Smallint => (5, 0),
        ConversionTables.Int => (10, 0),
        ConversionTables.Bigint => (19, 0),
        ConversionTables.SmallMoney => (10, 4),
        ConversionTables.Money => (19, 4),
        ConversionTables.Real => (7, 0),
        ConversionTables.Float => (15, 0),
        ConversionTables.DateTime => (null, 3),
        ConversionTables.SmallDateTime or ConversionTables.Date => (null, 0),
        _ => (null, null),
    };
}
