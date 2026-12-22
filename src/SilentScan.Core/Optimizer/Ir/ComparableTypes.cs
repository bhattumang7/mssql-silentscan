namespace SilentScan.Core.Optimizer.Ir;

public static class ComparableTypes
{
    private const byte ByteOrderedFlag = 8;

    private const byte EncryptedFlag = 0x10;

    private const byte DeterministicBit = 0x80;

    private const int RandomizedKind = 2;

    private const uint VectorMarker = 0xff;

    public static bool IsComparable(TypeInfo type, bool vectorsAllowed, Func<int, bool> validCollation)
    {
        ArgumentNullException.ThrowIfNull(validCollation);
        var encrypted = (type.Flags & EncryptedFlag) != 0;
        var randomized = encrypted && type.Xvt != TdsTypeCode.UserDefined
            && ((type.EncryptionByte1A >> 4) & 7) == RandomizedKind && (type.EncryptionByte1A & DeterministicBit) == 0;
        var ordinal = type.Ordinal ?? 0;
        if (!IsComparableOrdinal(ordinal) || randomized
            || (type.Xvt == TdsTypeCode.VarBinary && type.Dword4 == VectorMarker && !vectorsAllowed))
        {
            return IsByteOrderedUserType(type);
        }

        var collated = IsCharacterOrdinal(ordinal) || type.Xvt is TdsTypeCode.Text or TdsTypeCode.NText
            || (encrypted && type.Xvt != TdsTypeCode.UserDefined && TypeInfoConstruction.IsCharacterOrEncryptedCharacter(type));
        return !collated || validCollation(type.CollationWord) || IsByteOrderedUserType(type);
    }

    private static bool IsByteOrderedUserType(TypeInfo type) =>
        type.Xvt == TdsTypeCode.UserDefined && (type.Flags & ByteOrderedFlag) != 0;

    private static bool IsComparableOrdinal(int ordinal) => ordinal is <= 21 or 26 or >= 31 and <= 34;

    private static bool IsCharacterOrdinal(int ordinal) => ordinal is 13 or 14 or 16 or 17;
}
