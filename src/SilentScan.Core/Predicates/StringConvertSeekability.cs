using SilentScan.Core.TypeInference;

namespace SilentScan.Core.Predicates;

internal static class StringConvertSeekability
{
    public static bool Seekable(SqlType column, SqlType target)
    {
        if (!IsFixedLengthString(column) || !IsFixedLengthString(target))
        {
            return false;
        }

        if (column.IsUnicodeString == target.IsUnicodeString && SameCollation(column, target))
        {
            return false;
        }

        if (target.IsUnicodeString)
        {
            return column.IsNonUnicodeString ? WidensUnderTheSameCollation(column, target) : ReCollatesWithoutLosingTheSeek(column, target);
        }

        return false;
    }

    private static bool IsFixedLengthString(SqlType type) =>
        type.Category is SqlTypeCategory.Char or SqlTypeCategory.VarChar or SqlTypeCategory.NChar or SqlTypeCategory.NVarChar
        && !type.IsMax && type.Length is not null && type.Collation is not null;

    private static bool SameCollation(SqlType column, SqlType target) =>
        string.Equals(column.Collation!.Name, target.Collation!.Name, StringComparison.OrdinalIgnoreCase);

    private static bool WidensUnderTheSameCollation(SqlType column, SqlType target)
    {
        var (left, right) = (column.Collation!, target.Collation!);
        return BothBinary(left, right, "_BIN") || BothBinary(left, right, "_BIN2")
            || (left.IsWindowsFamily && right.IsWindowsFamily && SameCollation(column, target));
    }

    private static bool BothBinary(Collation left, Collation right, string suffix) =>
        left.Name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && right.Name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase);

    private static bool ReCollatesWithoutLosingTheSeek(SqlType column, SqlType target) =>
        column.Collation!.KeepsSeekWhenComparedUnder(target.Collation!);
}
