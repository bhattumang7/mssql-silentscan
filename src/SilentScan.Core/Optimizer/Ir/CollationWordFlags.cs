namespace SilentScan.Core.Optimizer.Ir;

public static class CollationWordFlags
{
    private const int Utf8Mask = 0x80;

    private const int SurrogateAwareMask = 0x100;

    private const int SortIdShift = 24;

    private const int ShortTableMask = 0x7f;

    private const int LastShortTableEntry = 100;

    public static bool IsUtf8(int collationWord) => (collationWord & Utf8Mask) != 0;

    public static bool IsSurrogateAware(int collationWord) => (collationWord & SurrogateAwareMask) != 0;

    public static bool CanCollateNonUnicode(int collationWord)
    {
        if ((collationWord & Utf8Mask) != 0)
        {
            return true;
        }

        if (((collationWord >> SortIdShift) & 0xff) == 0)
        {
            ArgumentOutOfRangeException.ThrowIfGreaterThan(collationWord & ShortTableMask, LastShortTableEntry, nameof(collationWord));
        }

        return CollationClassification.CodePageOfCollation(collationWord) != 0;
    }
}
