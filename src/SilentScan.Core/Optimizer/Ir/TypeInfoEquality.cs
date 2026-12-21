using SilentScan.Core.Rules;

namespace SilentScan.Core.Optimizer.Ir;

public static class TypeInfoEquality
{
    private const byte ComparedFlagMask = 0xbe;

    private const byte FlagBit0 = 0x01;

    private const byte CollectionFlag = 0x08;

    private const byte EncryptedFlag = 0x10;

    private const byte IgnoreDifferencesFlag = 0x40;

    private const uint IdentifiedTypeThreshold = 0x100;

    private const uint AliasTypeThreshold = 0xff;

    private const int CollationUnset = -1;

    private const int CollationFoldedBit = 0x80;

    private const byte TableTypeCode = 0xf3;

    public static bool IsEqual(TypeInfo first, TypeInfo second, bool requireFlagBit0 = false, bool includeAliasTypes = false, bool compareIdentity = true)
    {
        if (first.Xvt != second.Xvt)
        {
            return false;
        }

        if (requireFlagBit0 && ((first.Flags ^ second.Flags) & FlagBit0) != 0)
        {
            return false;
        }

        var ordinal = first.Ordinal ?? -1;
        if (ordinal >= 0 && (ConversionTables.IsString(ordinal) || ConversionTables.IsBinary(ordinal)) && ((first.Flags ^ second.Flags) & ComparedFlagMask) != 0)
        {
            return false;
        }

        if (!IsLegacyLargeObject(ordinal) && first.Length != second.Length)
        {
            return false;
        }

        if (IsNumeric(ordinal) && (first.Precision != second.Precision || first.Scale != second.Scale))
        {
            return false;
        }

        if (first.IsCharacter && !IsEqualCollation(first, second))
        {
            return false;
        }

        if (first.Xvt == TdsTypeCode.UserDefined || (includeAliasTypes && IsAliasType(first)) || first.Xvt == TableTypeCode)
        {
            if (!IsEqualIdentity(first, second, compareIdentity))
            {
                return false;
            }
        }

        if (ordinal >= 0 && ConversionTables.IsVariableTime(ordinal) && first.Scale != second.Scale)
        {
            return false;
        }

        if (first.Xvt == TdsTypeCode.Xml && (!IsEqualCollection(first, second) || ((first.Flags ^ second.Flags) & CollectionFlag) != 0))
        {
            return false;
        }

        if (IgnoresDifferences(first) || IgnoresDifferences(second))
        {
            return true;
        }

        if (IsEncrypted(first) != IsEncrypted(second))
        {
            return false;
        }

        return (first.Flags & EncryptedFlag) == 0 || first.Xvt == TdsTypeCode.UserDefined || IsEqualEncryptionInfo(first, second);
    }

    public static bool IsEqualCollation(TypeInfo first, TypeInfo second)
    {
        var firstWord = first.CollationWord;
        var secondWord = second.CollationWord;
        if (secondWord == CollationUnset || firstWord == CollationUnset)
        {
            return false;
        }

        if (IsNationalCharacter(first.Ordinal ?? -1) && IsNationalCharacter(second.Ordinal ?? -1))
        {
            firstWord &= ~CollationFoldedBit;
            secondWord &= ~CollationFoldedBit;
        }

        return firstWord == secondWord;
    }

    public static bool IsAliasType(TypeInfo type) =>
        type.Xvt != TableTypeCode && type.Xvt != TdsTypeCode.UserDefined && type.Dword4 > AliasTypeThreshold;

    public static bool IsEqualCollection(TypeInfo first, TypeInfo second) =>
        first.CollectionWord10 == second.CollectionWord10 && first.Word2 == second.Word2 && first.Qword8 == second.Qword8;

    public static bool IsEqualEncryptionInfo(TypeInfo first, TypeInfo second)
    {
        if (first.EncryptionWord18 != second.EncryptionWord18
            || first.Qword8 != second.Qword8
            || first.Word2 != second.Word2
            || first.EncryptionByte1A != second.EncryptionByte1A
            || first.UnencryptedXvt != second.UnencryptedXvt
            || first.EncryptionWord1C != second.EncryptionWord1C)
        {
            return false;
        }

        var underlying = new TypeInfo(first.UnencryptedXvt, 0, 0, 0, 0, 0).Ordinal ?? -1;
        if (IsNumeric(underlying) && (first.EncryptionByte1E != second.EncryptionByte1E || first.EncryptionByte1F != second.EncryptionByte1F))
        {
            return false;
        }

        if (underlying >= 0 && ConversionTables.IsVariableTime(underlying) && first.EncryptionByte1F != second.EncryptionByte1F)
        {
            return false;
        }

        return !new TypeInfo(first.UnencryptedXvt, 0, 0, 0, 0, 0).IsCharacter || IsEqualCollation(first, second);
    }

    private static bool IsEqualIdentity(TypeInfo first, TypeInfo second, bool compareIdentity)
    {
        if (first.Dword4 != second.Dword4)
        {
            return false;
        }

        if (first.Dword4 <= IdentifiedTypeThreshold)
        {
            return true;
        }

        return first.Word2 == second.Word2 && (!compareIdentity || first.Qword8 == second.Qword8);
    }

    private static bool IgnoresDifferences(TypeInfo type) => (type.Flags & IgnoreDifferencesFlag) != 0 && type.Xvt != TdsTypeCode.UserDefined;

    private static bool IsEncrypted(TypeInfo type) => (type.Flags & EncryptedFlag) != 0 && type.Xvt != TdsTypeCode.UserDefined;

    private static bool IsLegacyLargeObject(int ordinal) =>
        ordinal is ConversionTables.Text or ConversionTables.Image or ConversionTables.NText;

    private static bool IsNumeric(int ordinal) => ordinal is ConversionTables.Decimal or ConversionTables.Numeric;

    private static bool IsNationalCharacter(int ordinal) =>
        ordinal is ConversionTables.NChar or ConversionTables.NVarChar or ConversionTables.NText;
}
