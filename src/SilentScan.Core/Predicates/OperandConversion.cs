using SilentScan.Core.Rules;
using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

internal static class OperandConversion
{
    private const int HighestTiedFamilyPrecedence = 11;

    private static readonly HashSet<SqlTypeCategory> NarrowStrings = [SqlTypeCategory.VarChar, SqlTypeCategory.Char, SqlTypeCategory.Text];

    private static readonly HashSet<SqlTypeCategory> WideStrings = [SqlTypeCategory.NVarChar, SqlTypeCategory.NChar, SqlTypeCategory.NText];

    private static readonly HashSet<SqlTypeCategory> Binaries = [SqlTypeCategory.VarBinary, SqlTypeCategory.Binary, SqlTypeCategory.Image];

    public static int? Compare(SqlTypeCategory column, SqlTypeCategory operand)
    {
        var columnRank = ConversionModel.PrecedenceRank(column);
        var operandRank = ConversionModel.PrecedenceRank(operand);
        if (columnRank == 0 || operandRank == 0)
        {
            return null;
        }

        if (columnRank > HighestTiedFamilyPrecedence || operandRank > HighestTiedFamilyPrecedence)
        {
            return columnRank.CompareTo(operandRank);
        }

        if (columnRank == operandRank || SameFamily(column, operand))
        {
            return 0;
        }

        return columnRank.CompareTo(operandRank);
    }

    public static bool ConvertsColumn(SqlType? column, SqlType? operand) =>
        column is not null && operand is not null && Compare(column.Category, operand.Category) is < 0;

    public static bool KeepsColumnBare(SqlType? column, SqlType? operand) =>
        column is not null && operand is not null && Compare(column.Category, operand.Category) is >= 0;

    private static bool SameFamily(SqlTypeCategory first, SqlTypeCategory second) =>
        (NarrowStrings.Contains(first) && NarrowStrings.Contains(second))
        || (WideStrings.Contains(first) && WideStrings.Contains(second))
        || (Binaries.Contains(first) && Binaries.Contains(second));
}
