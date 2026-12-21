using SilentScan.Core.Rules;

namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct SortOrderRow(bool HasFirstPointer, bool HasSecondPointer, uint Flags, byte CodePageIndex);

public static class CollationClassification
{
    public const uint BinarySortOneFlag = 0x10000;

    public const uint BinarySortTwoFlag = 0x800;

    public const uint BinaryFlags = 0x10800;

    public const int Utf8CodePage = 65001;

    private const int Utf8FlagMask = 0x80;

    private const int ShortTableMask = 0x7f;

    private const int SortIdShift = 24;

    private static readonly SortOrderRow EmptyRow = new(false, false, 0, 0);

    private static readonly Dictionary<int, SortOrderRow> SortOrders = new()
    {
        [30] = new(true, true, 0x1e010008, 3),
        [31] = new(true, true, 0x1f00c008, 3),
        [32] = new(true, true, 0x2000d008, 3),
        [33] = new(true, true, 0x2100d008, 3),
        [34] = new(true, true, 0x2200f008, 3),
        [35] = new(true, true, 0x1e000808, 3),
        [40] = new(true, true, 0x28010008, 2),
        [41] = new(true, true, 0x2900c008, 2),
        [42] = new(true, true, 0x2a00d008, 2),
        [43] = new(true, true, 0x2b00d008, 2),
        [44] = new(true, true, 0x2c00f008, 2),
        [45] = new(true, true, 0x28000808, 2),
        [49] = new(true, true, 0x3100d008, 2),
        [50] = new(true, false, 0x10008, 1),
        [51] = new(true, true, 0x3300c008, 1),
        [52] = new(true, true, 0x3400d008, 1),
        [53] = new(true, true, 0x3500d008, 1),
        [54] = new(true, true, 0x3600f008, 1),
        [55] = new(true, true, 0x3700c008, 2),
        [56] = new(true, true, 0x3800d008, 2),
        [57] = new(true, true, 0x3900f008, 2),
        [58] = new(true, true, 0x3a00d00a, 2),
        [59] = new(true, true, 0x3b00c00a, 2),
        [60] = new(true, true, 0x3c00d00a, 2),
        [61] = new(true, true, 0x3d00d008, 2),
        [71] = new(true, false, 0xc008, 1),
        [72] = new(true, false, 0xd008, 1),
        [73] = new(true, false, 0xc005, 1),
        [74] = new(true, false, 0xc00a, 1),
        [75] = new(true, false, 0xc00e, 1),
        [80] = new(true, false, 0x1000d, 4),
        [81] = new(true, true, 0x5100c008, 4),
        [82] = new(true, true, 0x5200d008, 4),
        [83] = new(true, true, 0x5300c004, 4),
        [84] = new(true, true, 0x5400d004, 4),
        [85] = new(true, true, 0x5500c00d, 4),
        [86] = new(true, true, 0x5600d00d, 4),
        [87] = new(true, true, 0x5700c013, 4),
        [88] = new(true, true, 0x5800d013, 4),
        [89] = new(true, true, 0x5900c014, 4),
        [90] = new(true, true, 0x5a00d014, 4),
        [91] = new(true, true, 0x5b00c016, 4),
        [92] = new(true, true, 0x5c00d016, 4),
        [93] = new(true, true, 0x5d00c017, 4),
        [94] = new(true, true, 0x5e00d017, 4),
        [95] = new(true, true, 0x5f00c01c, 4),
        [96] = new(true, true, 0x6000d01c, 4),
        [97] = new(true, false, 0xc013, 4),
        [98] = new(true, false, 0xd013, 4),
        [104] = new(true, false, 0x10015, 5),
        [105] = new(true, true, 0x6900c008, 5),
        [106] = new(true, true, 0x6a00d008, 5),
        [107] = new(true, true, 0x6b00c01b, 5),
        [108] = new(true, true, 0x6c00d01b, 5),
        [112] = new(true, false, 0x10007, 6),
        [113] = new(true, true, 0x7100c008, 6),
        [114] = new(true, true, 0x7200d008, 6),
        [120] = new(true, true, 0x7800c008, 6),
        [121] = new(true, true, 0x7900d008, 6),
        [122] = new(true, true, 0x7a00c008, 6),
        [124] = new(true, true, 0x7c00f008, 6),
        [128] = new(true, false, 0x1001a, 7),
        [129] = new(true, true, 0x8100c01a, 7),
        [130] = new(true, true, 0x8200d01a, 7),
        [136] = new(true, false, 0x1000c, 8),
        [137] = new(true, true, 0x8900c008, 8),
        [138] = new(true, true, 0x8a00d008, 8),
        [144] = new(true, false, 0x10001, 9),
        [145] = new(true, true, 0x9100c008, 9),
        [146] = new(true, true, 0x9200d008, 9),
        [152] = new(true, false, 0x1001f, 10),
        [153] = new(true, true, 0x9900c008, 10),
        [154] = new(true, true, 0x9a00d008, 10),
        [155] = new(true, true, 0x9b00c01d, 10),
        [156] = new(true, true, 0x9c00d01d, 10),
        [157] = new(true, true, 0x9d00c01e, 10),
        [158] = new(true, true, 0x9e00d01e, 10),
        [159] = new(true, true, 0x9f00c01f, 10),
        [160] = new(true, true, 0xa000d01f, 10),
        [183] = new(true, true, 0xb700d005, 1),
        [184] = new(true, true, 0xb800d00a, 1),
        [185] = new(true, true, 0xb900d00a, 1),
        [186] = new(true, true, 0xba00d00e, 1),
        [192] = new(true, false, 0x10010, 109),
        [193] = new(true, false, 0xd010, 109),
        [194] = new(true, false, 0x10011, 12),
        [195] = new(true, false, 0xd011, 12),
        [196] = new(true, false, 0x10003, 13),
        [197] = new(true, false, 0xd003, 13),
        [198] = new(true, false, 0x10024, 14),
        [199] = new(true, false, 0xd024, 14),
        [200] = new(true, false, 0xc010, 109),
        [201] = new(true, false, 0xc011, 12),
        [202] = new(true, false, 0xc003, 13),
        [203] = new(true, false, 0xc024, 14),
        [204] = new(true, false, 0x10019, 15),
        [205] = new(true, false, 0xd019, 15),
        [206] = new(true, false, 0xc019, 15),
        [210] = new(true, true, 0xd200c008, 1),
        [211] = new(true, true, 0xd300c029, 1),
        [212] = new(true, true, 0xd400c005, 1),
        [213] = new(true, true, 0xd500c00a, 1),
        [214] = new(true, true, 0xd600c008, 1),
        [215] = new(true, true, 0xd700c028, 1),
        [216] = new(true, true, 0xd800c008, 1),
        [217] = new(true, true, 0xd900c00b, 1),
        [218] = new(true, true, 0xda00c005, 1),
        [219] = new(true, true, 0xdb00c029, 1),
    };

    private static readonly int[] ShortTableCodePages =
    [
        0, 1256, 1256, 950, 1250, 1252, 1251, 1253, 1252, 1252, 1252, 1252,
        1255, 1250, 1252, 1252, 932, 949, 0, 1250, 1250, 1251, 1250, 1250,
        1250, 874, 1254, 1251, 1250, 1257, 1257, 1257, 1258, 1251, 0, 0,
        936, 1256, 1252, 1257, 1252, 1252, 1250, 932, 949, 1252, 936, 950,
        932, 936, 936, 950, 950, 0, 1254, 1251, 1254, 1251, 1251, 0,
        0, 1251, 950, 1252, 949, 950, 950, 936, 936, 950, 950, 1252,
        932, 932, 1252, 1252, 1250, 1251, 1250, 1251, 1256, 1256, 1252, 1252,
        1251, 0, 1252, 1252, 1250, 0, 0, 0, 0, 1252, 0, 0,
        1252, 1252, 0, 1254, 1251, 6357066, 6750309, 7667784, 6815859, 7471171, 7012449, 7471175,
        7536709, 6357097, 7274571, 6815828, 6357076, 6357060, 6357060, 0, 7340115, 7209061, 6881350, 7274563,
        7209057, 7274571, 7077953, 7077996, 6881366, 7209065, 6357069, 7471221,
    ];

    private static readonly int[] SortOrderCodePages =
    [
        0, 1252, 850, 437, 1250, 1251, 1253, 1254, 1255, 1256, 1257, 0,
        949, 950, 936, 874, 1258, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
        65001, 932,
    ];

    public static int SortIdOf(TypeInfo type) => (type.CollationWord >> SortIdShift) & 0xff;

    public static SortOrderRow RowOf(int sortId) => SortOrders.TryGetValue(sortId, out var row) ? row : EmptyRow;

    public static bool IsNativeSort(TypeInfo type)
    {
        if (!IsNonUnicodeString(type))
        {
            return false;
        }

        var row = RowOf(SortIdOf(type));
        return row.HasFirstPointer && row.HasSecondPointer && (row.Flags & BinaryFlags) == 0;
    }

    public static bool IsBinarySortOne(TypeInfo type)
    {
        if (IsUnicodeString(type))
        {
            return ((type.CollationWord >> 16) & 1) != 0;
        }

        var sortId = SortIdOf(type);
        if (IsNativeSort(type))
        {
            var row = RowOf(sortId);
            return row.HasFirstPointer && (row.Flags & BinaryFlags) != 0;
        }

        return sortId != 0 ? (RowOf(sortId).Flags & BinarySortOneFlag) != 0 : (type.CollationWord & BinarySortOneFlag) != 0;
    }

    public static bool IsBinarySortTwo(TypeInfo type)
    {
        if (IsUnicodeString(type))
        {
            return (type.CollationWord & BinarySortTwoFlag) != 0;
        }

        if (IsNativeSort(type))
        {
            return false;
        }

        var sortId = SortIdOf(type);
        return ((sortId != 0 ? RowOf(sortId).Flags : (uint)type.CollationWord) & BinarySortTwoFlag) != 0;
    }

    public static bool IsWindowsSort(TypeInfo type)
    {
        if (IsUnicodeString(type))
        {
            return (type.CollationWord & BinaryFlags) == 0;
        }

        var sortId = SortIdOf(type);
        if (IsNonUnicodeString(type))
        {
            var row = RowOf(sortId);
            if (row.HasFirstPointer && row.HasSecondPointer && (row.Flags & BinaryFlags) == 0)
            {
                return false;
            }
        }

        return sortId != 0 ? (RowOf(sortId).Flags & BinaryFlags) == 0 : (type.CollationWord & BinaryFlags) == 0;
    }

    public static int CodePageOfCollation(int collationWord)
    {
        if ((collationWord & Utf8FlagMask) != 0)
        {
            return Utf8CodePage;
        }

        var sortId = (collationWord >> SortIdShift) & 0xff;
        return sortId == 0
            ? ShortTableCodePages[(collationWord & 0xff) & ShortTableMask]
            : SortOrderCodePages[RowOf(sortId).CodePageIndex];
    }

    private static bool IsNonUnicodeString(TypeInfo type) =>
        type.Ordinal is ConversionTables.Char or ConversionTables.VarChar or ConversionTables.Text;

    private static bool IsUnicodeString(TypeInfo type) =>
        type.Ordinal is ConversionTables.NChar or ConversionTables.NVarChar or ConversionTables.NText;
}
