namespace SilentScan.Core.TypeInference;

public sealed record SqlType(
    SqlTypeCategory Category,
    int? Length = null,
    int? Precision = null,
    int? Scale = null,
    Collation? Collation = null,
    bool IsMax = false,
    bool LengthKnown = true)
{

    public const int RealMantissaBits = 24;

    public const int RealPrecisionDigits = 7;

    public const int FloatPrecisionDigits = 15;

    public const int DefaultDecimalPrecision = 18;

    public bool IsStringFamily => Category is SqlTypeCategory.Char or SqlTypeCategory.VarChar
        or SqlTypeCategory.NChar or SqlTypeCategory.NVarChar or SqlTypeCategory.Text
        or SqlTypeCategory.NText;

    public bool LikeAgreesWithAsciiEquality =>
        Category is SqlTypeCategory.Char or SqlTypeCategory.VarChar
        && Collation is { } collation
        && collation.IsLatin1General
        && !collation.Name.Contains("_AI", StringComparison.OrdinalIgnoreCase);

    public bool IsUnicodeString => Category is SqlTypeCategory.NChar or SqlTypeCategory.NVarChar
        or SqlTypeCategory.NText;

    public bool IsNonUnicodeString => Category is SqlTypeCategory.Char or SqlTypeCategory.VarChar
        or SqlTypeCategory.Text;

    public bool IsNumericFamily => Category is SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt
        or SqlTypeCategory.Int or SqlTypeCategory.BigInt or SqlTypeCategory.SmallMoney
        or SqlTypeCategory.Money or SqlTypeCategory.Decimal or SqlTypeCategory.Real or SqlTypeCategory.Float;

    public bool IsBinaryFamily => Category is SqlTypeCategory.Binary or SqlTypeCategory.VarBinary;

    public bool IsLegacyLob => Category is SqlTypeCategory.Text or SqlTypeCategory.NText or SqlTypeCategory.Image;

    public bool IsLegalLegacyLobConversionTarget =>
        !IsLegacyLob || Collation is not { } collation || (!collation.IsUtf8 && !collation.IsSupplementaryCharacterAware);

    public static bool IsFractionalSecondsCategory(SqlTypeCategory category) => category is SqlTypeCategory.Time
        or SqlTypeCategory.DateTime2 or SqlTypeCategory.DateTimeOffset;

    public bool IsFractionalSecondsFamily => IsFractionalSecondsCategory(Category);

    public bool IsDateTimeFamily => Category is SqlTypeCategory.Date or SqlTypeCategory.Time
        or SqlTypeCategory.SmallDateTime or SqlTypeCategory.DateTime or SqlTypeCategory.DateTime2
        or SqlTypeCategory.DateTimeOffset;

    public (int Precision, int Scale)? ExactNumericFacets() => Category switch
    {
        SqlTypeCategory.TinyInt => (3, 0),
        SqlTypeCategory.SmallInt => (5, 0),
        SqlTypeCategory.Int => (10, 0),
        SqlTypeCategory.BigInt => (19, 0),
        SqlTypeCategory.SmallMoney => (10, 4),
        SqlTypeCategory.Money => (19, 4),
        SqlTypeCategory.Decimal when Precision is { } p && Scale is { } s => (p, s),
        _ => null,
    };

    public int? ExactNumericDigits(int? defaultDecimalPrecision = null) =>
        Category == SqlTypeCategory.Decimal
            ? Precision ?? defaultDecimalPrecision
            : ExactNumericFacets()?.Precision;

    public int? ApproximateDigitsKept() => Category switch
    {
        SqlTypeCategory.Real => RealPrecisionDigits,
        SqlTypeCategory.Float => Precision is <= RealMantissaBits ? RealPrecisionDigits : FloatPrecisionDigits,
        _ => null,
    };

    public override string ToString()
    {
        var baseName = Category.ToString();
        var facet = FormatFacet();
        var collationSuffix = Collation is { } c ? $" COLLATE {c.Name}" : string.Empty;
        return $"{baseName}{facet}{collationSuffix}";
    }

    private string FormatFacet()
    {
        if (IsMax)
        {
            return "(max)";
        }

        if (Length is { } len)
        {
            return $"({len})";
        }

        if (Precision is { } p)
        {
            return Scale is { } s ? $"({p},{s})" : $"({p})";
        }

        return string.Empty;
    }
}
