using SilentScan.Core.Rules;

namespace SilentScan.Core.Optimizer.Ir;

public static class WindowsCollationId
{
    private const int LocaleMask = 0xffffff;

    private const int SortOrderCount = 220;

    public static int Of(TypeInfo type)
    {
        var ordinal = type.Ordinal ?? throw new ArgumentOutOfRangeException(nameof(type));
        if (ordinal is not (ConversionTables.NChar or ConversionTables.NVarChar or ConversionTables.NText))
        {
            var sortId = CollationClassification.SortIdOf(type);
            if (sortId >= SortOrderCount)
            {
                throw new ArgumentOutOfRangeException(nameof(type));
            }

            if (sortId != 0)
            {
                return (int)CollationClassification.RowOf(sortId).Flags;
            }
        }

        return type.CollationWord & LocaleMask;
    }
}
