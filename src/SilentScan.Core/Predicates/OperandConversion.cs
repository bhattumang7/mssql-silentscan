using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

internal static class OperandConversion
{
    private const int HighestTiedFamilyPrecedence = 11;

    private static readonly Dictionary<SqlTypeCategory, int> Precedence = new()
    {
        [SqlTypeCategory.VarBinary] = 1,
        [SqlTypeCategory.Binary] = 2,
        [SqlTypeCategory.VarChar] = 3,
        [SqlTypeCategory.Char] = 4,
        [SqlTypeCategory.NVarChar] = 5,
        [SqlTypeCategory.NChar] = 6,
        [SqlTypeCategory.UniqueIdentifier] = 7,
        [SqlTypeCategory.Timestamp] = 8,
        [SqlTypeCategory.Bit] = 12,
        [SqlTypeCategory.TinyInt] = 13,
        [SqlTypeCategory.SmallInt] = 14,
        [SqlTypeCategory.Int] = 15,
        [SqlTypeCategory.BigInt] = 16,
        [SqlTypeCategory.SmallMoney] = 17,
        [SqlTypeCategory.Money] = 18,
        [SqlTypeCategory.Decimal] = 19,
        [SqlTypeCategory.Real] = 20,
        [SqlTypeCategory.Float] = 21,
        [SqlTypeCategory.Time] = 22,
        [SqlTypeCategory.Date] = 23,
        [SqlTypeCategory.SmallDateTime] = 24,
        [SqlTypeCategory.DateTime] = 25,
        [SqlTypeCategory.DateTime2] = 26,
        [SqlTypeCategory.DateTimeOffset] = 27,
    };

    private static readonly HashSet<SqlTypeCategory> NarrowStrings = [SqlTypeCategory.VarChar, SqlTypeCategory.Char];

    private static readonly HashSet<SqlTypeCategory> WideStrings = [SqlTypeCategory.NVarChar, SqlTypeCategory.NChar];

    private static readonly HashSet<SqlTypeCategory> Binaries = [SqlTypeCategory.VarBinary, SqlTypeCategory.Binary];

    public static int? Compare(SqlTypeCategory column, SqlTypeCategory operand)
    {
        if (!Precedence.TryGetValue(column, out var columnRank) || !Precedence.TryGetValue(operand, out var operandRank))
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
