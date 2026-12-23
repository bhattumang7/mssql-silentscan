using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Optimizer.Engine.Cardinality;

internal static class ImplicitJoinConversion
{
    public static bool ConvertedKeyHasNoHistogram(SqlType? left, SqlType? right) =>
        left is not null
        && right is not null
        && ((IsCharacter(left.Category) && NeverOrdersWithCharacter(right.Category))
            || (IsCharacter(right.Category) && NeverOrdersWithCharacter(left.Category)));

    public static bool LegacyHistogramsNotComparable(SqlType? left, SqlType? right) =>
        left is not null
        && right is not null
        && IsCharacter(left.Category)
        && IsCharacter(right.Category)
        && left.IsUnicodeString != right.IsUnicodeString;

    public static bool SharesByteCharacterOrder(SqlType? left, SqlType? right) =>
        left is { Category: SqlTypeCategory.Char or SqlTypeCategory.VarChar }
        && right is { Category: SqlTypeCategory.Char or SqlTypeCategory.VarChar }
        && Equals(left.Collation, right.Collation)
        && EngineSqlSortOrder.SortKeyIdOf(left.Collation) is not null;

    public static bool ConvertedKeysShareHistogramOrder(SqlType? left, SqlType? right) =>
        left is not null
        && right is not null
        && ((IsNumber(left.Category) && IsNumber(right.Category))
            || (IsDateValued(left.Category) && IsDateValued(right.Category)));

    public static bool IsCharacter(SqlTypeCategory category) =>
        category is SqlTypeCategory.Char or SqlTypeCategory.VarChar or SqlTypeCategory.NChar or SqlTypeCategory.NVarChar;

    public static bool IsNumber(SqlTypeCategory category) =>
        category is SqlTypeCategory.TinyInt or SqlTypeCategory.SmallInt or SqlTypeCategory.Int or SqlTypeCategory.BigInt
            or SqlTypeCategory.SmallMoney or SqlTypeCategory.Money or SqlTypeCategory.Decimal
            or SqlTypeCategory.Real or SqlTypeCategory.Float;

    public static bool IsDateValued(SqlTypeCategory category) =>
        category is SqlTypeCategory.Date or SqlTypeCategory.SmallDateTime or SqlTypeCategory.DateTime
            or SqlTypeCategory.DateTime2;

    private static bool NeverOrdersWithCharacter(SqlTypeCategory category) =>
        IsNumber(category)
        || IsDateValued(category)
        || category is SqlTypeCategory.Time or SqlTypeCategory.DateTimeOffset or SqlTypeCategory.Bit
            or SqlTypeCategory.UniqueIdentifier;
}
