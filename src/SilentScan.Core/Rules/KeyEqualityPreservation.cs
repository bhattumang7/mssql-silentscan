using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Rules;

public static class KeyEqualityPreservation
{
    private enum Family
    {
        None,
        Integer,
        Decimal,
        Approximate,
        Temporal,
        Time,
        Bit,
        UniqueIdentifier,
    }

    public static bool Holds(SqlType? keyColumn, SqlType? otherOperand)
    {
        if (keyColumn is null || otherOperand is null)
        {
            return false;
        }

        if (keyColumn.IsStringFamily || otherOperand.IsStringFamily)
        {
            return StringsShareCollation(keyColumn, otherOperand);
        }

        return Holds(FamilyOf(keyColumn.Category), FamilyOf(otherOperand.Category));
    }

    private static bool Holds(Family key, Family other) =>
        key != Family.None
        && (key == other
            || (key, other) is (Family.Integer, Family.Decimal) or (Family.Decimal, Family.Integer)
                or (Family.Approximate, Family.Integer) or (Family.Approximate, Family.Decimal));

    private static bool StringsShareCollation(SqlType keyColumn, SqlType otherOperand) =>
        keyColumn is { IsStringFamily: true, IsLegacyLob: false, Collation: { } keyCollation }
        && otherOperand is { IsStringFamily: true, IsLegacyLob: false, Collation: { } otherCollation }
        && keyCollation.EqualsForType(otherCollation, keyColumn.IsUnicodeString && otherOperand.IsUnicodeString)
        && (!keyColumn.IsNonUnicodeString || !otherOperand.IsUnicodeString || !keyCollation.IsSqlFamily);

    public static bool UnicodeOperandMergesKeys(SqlType keyColumn) =>
        keyColumn is { IsNonUnicodeString: true, Collation.IsSqlFamily: true };

    public static bool ComparisonMergesKeys(SqlType keyColumn, SqlType otherOperand)
    {
        if (keyColumn.IsStringFamily)
        {
            return otherOperand.IsStringFamily
                ? otherOperand.IsUnicodeString && UnicodeOperandMergesKeys(keyColumn)
                : FamilyOf(otherOperand.Category) != Family.None || otherOperand.ExactNumericDigits() is not null;
        }

        return otherOperand.Category switch
        {
            SqlTypeCategory.Float => keyColumn.ExactNumericDigits() > SqlType.FloatPrecisionDigits,
            SqlTypeCategory.Real => keyColumn.ExactNumericDigits() > SqlType.RealPrecisionDigits,
            _ => false,
        };
    }

    private static Family FamilyOf(SqlTypeCategory category) => category switch
    {
        SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt => Family.Integer,
        SqlTypeCategory.Decimal or SqlTypeCategory.Money or SqlTypeCategory.SmallMoney => Family.Decimal,
        SqlTypeCategory.Real or SqlTypeCategory.Float => Family.Approximate,
        SqlTypeCategory.Date or SqlTypeCategory.SmallDateTime or SqlTypeCategory.DateTime
            or SqlTypeCategory.DateTime2 or SqlTypeCategory.DateTimeOffset => Family.Temporal,
        SqlTypeCategory.Time => Family.Time,
        SqlTypeCategory.Bit => Family.Bit,
        SqlTypeCategory.UniqueIdentifier => Family.UniqueIdentifier,
        _ => Family.None,
    };
}
