using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

internal static class KeyOperandTypeRules
{
    private const int DefaultFractionalScale = 7;

    public static bool KeepsColumnUnconverted(SqlType? column, SqlType? operand)
    {
        if (column is null || operand is null || OperandConversion.Compare(column.Category, operand.Category) is not { } order)
        {
            return false;
        }

        return order > 0 || (order == 0 && SameCategoryFits(column, operand));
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
