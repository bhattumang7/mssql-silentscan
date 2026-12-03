using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

internal static class KeyOperandTypeRules
{
    private const int DefaultFractionalScale = 7;

    private static readonly Dictionary<SqlTypeCategory, int> Precedence = new()
    {
        [SqlTypeCategory.Char] = 1,
        [SqlTypeCategory.VarChar] = 2,
        [SqlTypeCategory.NChar] = 3,
        [SqlTypeCategory.NVarChar] = 4,
        [SqlTypeCategory.UniqueIdentifier] = 5,
        [SqlTypeCategory.Bit] = 6,
        [SqlTypeCategory.TinyInt] = 7,
        [SqlTypeCategory.SmallInt] = 8,
        [SqlTypeCategory.Int] = 9,
        [SqlTypeCategory.BigInt] = 10,
        [SqlTypeCategory.SmallMoney] = 11,
        [SqlTypeCategory.Money] = 12,
        [SqlTypeCategory.Decimal] = 13,
        [SqlTypeCategory.Real] = 14,
        [SqlTypeCategory.Float] = 15,
        [SqlTypeCategory.Time] = 16,
        [SqlTypeCategory.Date] = 17,
        [SqlTypeCategory.SmallDateTime] = 18,
        [SqlTypeCategory.DateTime] = 19,
        [SqlTypeCategory.DateTime2] = 20,
        [SqlTypeCategory.DateTimeOffset] = 21,
    };

    public static bool KeepsColumnUnconverted(SqlType? column, SqlType? operand)
    {
        if (column is null || operand is null
            || !Precedence.TryGetValue(column.Category, out var columnRank)
            || !Precedence.TryGetValue(operand.Category, out var operandRank))
        {
            return false;
        }

        return operandRank < columnRank || (operandRank == columnRank && SameCategoryFits(column, operand));
    }

    private static bool SameCategoryFits(SqlType column, SqlType operand) => column.Category switch
    {
        SqlTypeCategory.Decimal => DecimalFits(column, operand),
        SqlTypeCategory.Time or SqlTypeCategory.DateTime2 or SqlTypeCategory.DateTimeOffset =>
            (operand.Scale ?? DefaultFractionalScale) <= (column.Scale ?? DefaultFractionalScale),
        _ => true,
    };

    private static bool DecimalFits(SqlType column, SqlType operand) =>
        column.Precision is { } columnPrecision && column.Scale is { } columnScale
        && operand.Precision is { } operandPrecision && operand.Scale is { } operandScale
        && operandScale <= columnScale
        && operandPrecision - operandScale <= columnPrecision - columnScale;
}
