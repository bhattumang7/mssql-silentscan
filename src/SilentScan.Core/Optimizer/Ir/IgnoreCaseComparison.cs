using SilentScan.Core.Rules;

namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct AsciiWeightTable(ReadOnlyMemory<byte> Weights, ReadOnlyMemory<byte> Special);

public abstract class IgnoreCaseComparison
{
    private const uint EnglishLocale = 0x409;

    private const int EnglishShortcutMask = 0x1000;

    private const int VersionShift = 0x11;

    private const int VersionMask = 0x7f;

    private const int SortIdShift = 24;

    private const int ShortTableMask = 0x7f;

    private const int LastWeightVersion = 2;

    private const int LastWeightIndex = 0x5e;

    private const char Space = ' ';

    private const int ResultBias = 2;

    private const int Less = 1;

    private const int Equal = 2;

    private const int Greater = 3;

    private static readonly uint[] Locales =
    [
        0, 1025, 1164, 1028, 1029, 1030, 1157, 1032, 1033, 1034, 1035, 1036, 1037, 1038, 1039, 1155, 1041, 1042,
        1153, 1045, 1048, 1049, 1050, 1051, 1052, 1054, 1055, 1058, 1060, 1061, 1062, 1063, 1066, 1071, 1081,
        2048, 2052, 1152, 1150, 2087, 3082, 66567, 66574, 66577, 66578, 66615, 133124, 197636, 1041, 2052, 133124,
        197636, 1028, 1081, 1068, 1087, 1091, 1092, 1071, 1114, 1125, 2092, 3076, 1148, 1042, 1028, 197636, 2052,
        133124, 5124, 136196, 1030, 1041, 263185, 1044, 1047, 2074, 3098, 5146, 8218, 1056, 1065, 1146, 1070,
        1133, 1082, 1083, 2107, 1090, 1093, 1101, 1123, 1105, 1106, 1107, 1108, 1122, 2143, 1121, 1068, 2092,
    ];

    protected abstract AsciiWeightTable WeightsOfVersion(int version);

    protected abstract int CompareThroughSortManager(uint locale, int flags, int version, string first, int firstLength, string second, int secondLength);

    protected abstract int CompareThroughFastSortManager(int flags, int version, string first, int firstLength, string second, int secondLength);

    public static uint LocaleOf(TypeInfo type)
    {
        var sortId = (type.CollationWord >> SortIdShift) & 0xff;
        var index = IsUnicodeOrdinal(TypeClassPredicates.OrdinalOf(type.Xvt)) || sortId == 0
            ? type.CollationWord & ShortTableMask
            : (int)(CollationClassification.RowOf(sortId).Flags & ShortTableMask);
        return index < Locales.Length ? Locales[index] : throw new ArgumentOutOfRangeException(nameof(type));
    }

    public static int ComparisonFlags(TypeInfo type)
    {
        var sortId = (type.CollationWord >> SortIdShift) & 0xff;
        var word = IsUnicodeOrdinal(TypeClassPredicates.OrdinalOf(type.Xvt)) || sortId == 0
            ? (uint)type.CollationWord
            : CollationClassification.RowOf(sortId).Flags;
        var flags = (int)((word >> 12) & 1);
        if ((word & 0x2000) != 0)
        {
            flags |= 2;
        }

        if ((word & 0x4000) != 0)
        {
            flags |= 0x10000;
        }

        if ((word & 0x8000) != 0)
        {
            flags |= 0x20000;
        }

        if ((word & 0x200) != 0)
        {
            flags |= 8;
        }

        return flags;
    }

    public static bool HasAnyBinarySort(TypeInfo type)
    {
        var ordinal = TypeClassPredicates.OrdinalOf(type.Xvt);
        if (!IsUnicodeOrdinal(ordinal))
        {
            var sortId = (type.CollationWord >> SortIdShift) & 0xff;
            var row = CollationClassification.RowOf(sortId);
            if (ordinal is ConversionTables.Char or ConversionTables.VarChar or ConversionTables.Text
                && row.HasFirstPointer && row.HasSecondPointer && (row.Flags & CollationClassification.BinaryFlags) == 0)
            {
                return false;
            }

            if (sortId != 0)
            {
                return (row.Flags & CollationClassification.BinaryFlags) != 0;
            }
        }

        return (type.CollationWord & CollationClassification.BinaryFlags) != 0;
    }

    public bool AreEqualIgnoringCase(int collationWord, string first, int firstBytes, string second, int secondBytes) =>
        CompareIgnoringCase(TypeInfoConstruction.CreateWithCollation(TdsTypeCode.NVarChar, true, collationWord), first, firstBytes, second, secondBytes) == 0;

    public int CompareIgnoringCase(TypeInfo type, string first, int firstBytes, string second, int secondBytes)
    {
        var locale = LocaleOf(type);
        var version = (int)((uint)type.CollationWord >> VersionShift) & VersionMask;
        var firstLength = (int)((uint)firstBytes >> 1);
        var secondLength = (int)((uint)secondBytes >> 1);
        if (locale == EnglishLocale && (type.CollationWord & EnglishShortcutMask) != 0)
        {
            return CompareEnglishIgnoringCase(ComparisonFlags(type), version, first, firstLength, second, secondLength) - ResultBias;
        }

        var flags = HasAnyBinarySort(type) ? 1 : ComparisonFlags(type) | 1;
        return CompareThroughSortManager(locale, flags, version, first, firstLength, second, secondLength) - ResultBias;
    }

    public int CompareEnglishIgnoringCase(int flags, int version, string first, int firstLength, string second, int secondLength)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan((uint)version, (uint)LastWeightVersion, nameof(version));
        var table = WeightsOfVersion(version);
        var weights = table.Weights.Span;
        var special = table.Special.Span;
        var wholeFirst = firstLength == -1 ? TerminatedLength(first) : firstLength;
        var wholeSecond = secondLength == -1 ? TerminatedLength(second) : secondLength;
        var firstLeft = wholeFirst;
        var secondLeft = wholeSecond;
        var i = 0;
        var j = 0;
        while (true)
        {
            if (firstLeft == 0)
            {
                if (flags < 0)
                {
                    return Equal;
                }

                while (secondLeft != 0 && second[j] == Space)
                {
                    j++;
                    secondLeft--;
                }

                if (secondLeft == 0)
                {
                    return Equal;
                }

                var tail = second[j] - Space;
                if ((uint)tail > LastWeightIndex || special[tail] != 0)
                {
                    break;
                }

                return weights[0] <= weights[tail] ? Less : Greater;
            }

            if (secondLeft == 0)
            {
                while (first[i] == Space)
                {
                    i++;
                    if (--firstLeft == 0)
                    {
                        return Equal;
                    }
                }

                var tail = first[i] - Space;
                if ((uint)tail > LastWeightIndex || special[tail] != 0)
                {
                    break;
                }

                return weights[0] <= weights[tail] ? Greater : Less;
            }

            var a = first[i] - Space;
            var b = second[j] - Space;
            if ((uint)a > LastWeightIndex || (uint)b > LastWeightIndex)
            {
                break;
            }

            if (weights[a] != weights[b])
            {
                if ((special[a] | special[b]) != 0)
                {
                    break;
                }

                return weights[a] <= weights[b] ? Less : Greater;
            }

            i++;
            j++;
            firstLeft--;
            secondLeft--;
        }

        return CompareThroughFastSortManager(flags, version, first, wholeFirst, second, wholeSecond);
    }

    private static int TerminatedLength(string value)
    {
        var end = value.IndexOf('\0', StringComparison.Ordinal);
        return end < 0 ? value.Length : end;
    }

    private static bool IsUnicodeOrdinal(int ordinal) => ordinal is ConversionTables.NChar or ConversionTables.NVarChar or ConversionTables.NText;
}
