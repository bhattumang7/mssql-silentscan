using System.Globalization;

namespace SilentScan.Core.Optimizer.Ir;

public interface ICollationHost
{
    byte Utf8FeatureByte { get; }

    byte GlobalTraceByte { get; }

    byte ModernJapaneseFeatureByte { get; }

    int ConvertProbeCharacter(int codePage);

    int TestLeadByte(int codePage, byte value);

    int LastSystemError();
}

public readonly record struct CollationName(string Text, int ByteLength);

public static class CollationNames
{
    public const string UnknownName = "unknown collation";

    public const int ConflictBufferBytes = 0x100;

    private const uint Utf8Bit = 0x80;

    private const uint ShortIndexMask = 0x7f;

    private const int VersionShift = 17;

    private const uint VersionMask = 0x7f;

    private const int HighestVersion = 4;

    private const int SortIdShift = 24;

    private const uint SupplementaryBit = 0x100;

    private const uint SensitivityBit = 0x200;

    private const uint BinaryTwoBit = 0x800;

    private const uint IgnoreCaseBit = 0x1000;

    private const uint IgnoreAccentBit = 0x2000;

    private const uint IgnoreKanaBit = 0x4000;

    private const uint IgnoreWidthBit = 0x8000;

    private const uint BinaryOneBit = 0x10000;

    private const uint BinaryMask = 0x10800;

    private const uint FlagField = 0x1ff00;

    private const uint BinaryTwoWithSupplementary = 0x400;

    private const uint LatinGeneralLocale = 0x409;

    private const uint CodePointCollation = 0xc08;

    private const uint Latin850BinaryTwo = 0x28000808;

    private const uint Latin437BinaryTwo = 0x1e000808;

    private const uint BinaryLocale = 0x8200;

    private const string CodePointName = "UNICODE_CODEPOINT";

    private const string Latin850BinaryTwoName = "SQL_Latin1_General_CP850_BIN2";

    private const string Latin437BinaryTwoName = "SQL_Latin1_General_CP437_BIN2";

    private const int InvalidParameterError = 87;

    public static bool IsKnownVersion(byte version) => version <= HighestVersion;

    public static bool Utf8CollationsEnabled(ICollationHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        return host.Utf8FeatureByte != 0 && (sbyte)host.GlobalTraceByte >= 0;
    }

    public static bool ModernJapaneseCollationsEnabled(ICollationHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        return host.ModernJapaneseFeatureByte != 0;
    }

    public static bool IsValidVersion160(uint collation) => (collation & SupplementaryBit) != 0 && (collation & Utf8Bit) != 0;

    public static bool IsCodePageSupported(uint collation, ICollationHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        var sortId = (int)(collation >> SortIdShift);
        var word = sortId != 0 ? CollationClassification.RowOf(sortId).Flags : collation;
        if ((word & Utf8Bit) == 0 && word >> SortIdShift == 0)
        {
            _ = WindowsRow(word);
        }

        var codePage = CollationClassification.CodePageOfCollation(unchecked((int)word));
        byte leadByte;
        switch (codePage)
        {
            case 932:
            case 949:
                leadByte = 0x81;
                break;
            case 936:
            case 950:
                leadByte = 0xa1;
                break;
            default:
                return host.ConvertProbeCharacter(codePage) != 0 || host.LastSystemError() != InvalidParameterError;
        }

        if (host.ConvertProbeCharacter(codePage) == 0 && host.LastSystemError() == InvalidParameterError)
        {
            return false;
        }

        return host.TestLeadByte(codePage, leadByte) != 0 || host.LastSystemError() != InvalidParameterError;
    }

    public static bool IsValid(uint collation, bool checkOsCodePage, ICollationHost host)
    {
        ArgumentNullException.ThrowIfNull(host);
        var version = (byte)((collation >> VersionShift) & VersionMask);
        var index = collation & ShortIndexMask;
        var sortId = (int)(collation >> SortIdShift);
        if ((collation & Utf8Bit) != 0)
        {
            if (!Utf8CollationsEnabled(host) || sortId != 0)
            {
                return false;
            }

            var latinBinary = (collation & BinaryTwoBit) != 0 && version == 2
                && index < CollationNameTables.Windows.Length && CollationNameTables.Windows[index].LocaleId == LatinGeneralLocale;
            if ((collation & SupplementaryBit) == 0 && !latinBinary)
            {
                return false;
            }
        }

        if (index >= CollationNameTables.Windows.Length)
        {
            return false;
        }

        if (sortId != 0 && !CollationClassification.RowOf(sortId).HasFirstPointer)
        {
            return false;
        }

        if (!HasConsistentBinaryBits(collation & FlagField))
        {
            return false;
        }

        if (checkOsCodePage && !IsCodePageSupported(collation, host))
        {
            return false;
        }

        if (!IsKnownVersion(version))
        {
            return false;
        }

        var supplementary = collation & SupplementaryBit;
        var binary = collation & BinaryMask;
        if (supplementary != 0 && (version < 1 || sortId != 0 || binary != 0))
        {
            return false;
        }

        if (version == 3 && (!ModernJapaneseCollationsEnabled(host) || (supplementary == 0 && binary == 0)))
        {
            return false;
        }

        if (version == 4 && !IsValidVersion160(collation))
        {
            return false;
        }

        if ((collation & SensitivityBit) == 0)
        {
            return true;
        }

        return version == 3 && sortId == 0 && binary == 0 && supplementary != 0;
    }

    public static CollationName? NonStandardName(uint collation, int byteCapacity)
    {
        if (collation == CodePointCollation)
        {
            return byteCapacity < CodePointName.Length * 2 ? null : new CollationName(CodePointName, CodePointName.Length * 2);
        }

        uint flags = 0;
        flags |= (collation & IgnoreCaseBit) != 0 ? 1u : 0;
        flags |= (collation & IgnoreAccentBit) != 0 ? 2u : 0;
        flags |= (collation & IgnoreKanaBit) != 0 ? 0x10000u : 0;
        flags |= (collation & IgnoreWidthBit) != 0 ? 0x20000u : 0;
        flags |= (collation & SensitivityBit) != 0 ? 8u : 0;
        var locale = (collation & BinaryMask) != 0 ? BinaryLocale : WindowsRow(collation).LocaleId;
        var name = string.Create(CultureInfo.InvariantCulture, $"Compatibility_{collation >> SortIdShift}_{locale:x}_{flags:x}");
        return name.Length * 2 > byteCapacity ? null : new CollationName(name, name.Length * 2);
    }

    public static string? WindowsShortName(byte index, byte version, int characterCapacity)
    {
        if (index >= CollationNameTables.Windows.Length || CollationNameTables.Windows[index].Name is not { } name)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        if (version != 0)
        {
            var suffix = (version * 10) + version switch
            {
                3 => 110,
                4 => 120,
                _ => 80,
            };
            name = string.Create(CultureInfo.InvariantCulture, $"{name}_{suffix}");
        }

        return name.Length < characterCapacity ? name : null;
    }

    public static CollationName? NameOf(uint collation, int byteCapacity, ICollationHost host)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(byteCapacity);
        if (!IsValid(collation, false, host))
        {
            return null;
        }

        var sortId = (int)(collation >> SortIdShift);
        if (collation is not (Latin850BinaryTwo or Latin437BinaryTwo))
        {
            if (collation == CodePointCollation)
            {
                return NonStandardName(collation, byteCapacity);
            }

            if (sortId != 0 && CollationClassification.RowOf(sortId).Flags != collation)
            {
                return NonStandardName(collation, byteCapacity);
            }
        }

        if (sortId != 0 && collation == Latin850BinaryTwo)
        {
            return Sized(Latin850BinaryTwoName, byteCapacity);
        }

        if (sortId != 0 && collation == Latin437BinaryTwo)
        {
            return Sized(Latin437BinaryTwoName, byteCapacity);
        }

        if (sortId != 0)
        {
            if (CollationClassification.RowOf(sortId).Flags != collation)
            {
                return null;
            }

            return Sized(CollationNameTables.SortOrders[sortId], byteCapacity);
        }

        return WindowsName(collation, byteCapacity);
    }

    public static string ConflictName(uint collation, ICollationHost host) =>
        NameOf(collation, ConflictBufferBytes, host)?.Text ?? UnknownName;

    private static CollationName? Sized(string name, int byteCapacity) =>
        name.Length * 2 > byteCapacity ? null : new CollationName(name, name.Length * 2);

    private static CollationName? WindowsName(uint collation, int byteCapacity)
    {
        var index = (byte)(collation & ShortIndexMask);
        if (WindowsRow(collation).Name is null)
        {
            return null;
        }

        var version = (byte)((collation >> VersionShift) & VersionMask);
        var binaryOne = (collation & BinaryOneBit) != 0;
        var binaryTwo = !binaryOne && (collation & BinaryTwoBit) != 0;
        if (binaryTwo && (collation & FlagField) != BinaryTwoBit)
        {
            return null;
        }

        var suffix = "";
        if (binaryOne)
        {
            suffix = "_BIN";
        }
        else if (binaryTwo)
        {
            suffix = "_BIN2";
        }
        else
        {
            suffix += (collation & IgnoreCaseBit) != 0 ? "_CI" : "_CS";
            suffix += (collation & IgnoreAccentBit) != 0 ? "_AI" : "_AS";
            suffix += (collation & IgnoreKanaBit) != 0 ? "" : "_KS";
            suffix += (collation & IgnoreWidthBit) != 0 ? "" : "_WS";
            suffix += (collation & SupplementaryBit) != 0 && version != 3 ? "_SC" : "";
            suffix += (collation & SensitivityBit) == 0 && version == 3 ? "_VSS" : "";
        }

        suffix += (collation & Utf8Bit) != 0 ? "_UTF8" : "";
        if (WindowsShortName(index, version, byteCapacity / 2) is not { } shortName)
        {
            return null;
        }

        var name = shortName + suffix;
        var length = name.Length * 2;
        return length + 2 > byteCapacity ? null : new CollationName(name, length);
    }

    private static WindowsCollationRow WindowsRow(uint collation)
    {
        var index = collation & ShortIndexMask;
        return index < CollationNameTables.Windows.Length
            ? CollationNameTables.Windows[index]
            : throw new ArgumentOutOfRangeException(nameof(collation));
    }

    private static bool HasConsistentBinaryBits(uint field)
    {
        if ((field & BinaryOneBit) != 0)
        {
            return field == BinaryOneBit;
        }

        return (field & BinaryTwoBit) == 0 || ((field - BinaryTwoBit) & ~BinaryTwoWithSupplementary) == 0;
    }
}

public sealed class CollationConflictNames(uint first, uint second, ICollationHost host)
{
    private string? firstName;

    private string? secondName;

    public string First => firstName ??= CollationNames.ConflictName(first, host);

    public string Second => secondName ??= CollationNames.ConflictName(second, host);
}
