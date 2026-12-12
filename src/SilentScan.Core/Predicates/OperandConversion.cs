using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

internal static class OperandConversion
{
    public static int? Compare(SqlTypeCategory column, SqlTypeCategory operand) =>
        ConversionType.OrdinalOf(column) is { } colOrd && ConversionType.OrdinalOf(operand) is { } opOrd
            ? ConversionModel.RelativePrecedence(colOrd, opOrd)
            : null;

    public static bool ConvertsColumn(SqlType? column, SqlType? operand) =>
        column is not null && operand is not null && Compare(column.Category, operand.Category) is < 0;

    public static bool KeepsColumnBare(SqlType? column, SqlType? operand) =>
        column is not null && operand is not null && Compare(column.Category, operand.Category) is >= 0;
}
