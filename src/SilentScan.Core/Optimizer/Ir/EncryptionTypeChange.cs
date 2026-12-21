using SilentScan.Core.Rules;

namespace SilentScan.Core.Optimizer.Ir;

public enum EncryptionChangeReason
{
    None = 0,
    EnclaveNotAllowed = 1,
    UnderlyingTypesDiffer = 2,
    CollationNotBinary = 3,
}

public static class EncryptionTypeChange
{
    private const byte EncryptedFlag = 0x10;

    private const byte ClearEncryptedFlag = 0xef;

    private const int CharacterEncryptionKind = 2;

    private const int FixedPointFirst = 10;

    private const int FixedPointSecond = 11;

    private const int TextOrdinal = 22;

    private const int ImageOrdinal = 23;

    private const int NationalTextOrdinal = 24;

    private const int TimeFirst = 32;

    private const int TimeLast = 34;

    private const uint AliasLengthThreshold = 0x100;

    public static bool IsEncrypted(TypeInfo type) => (type.Flags & EncryptedFlag) != 0 && type.Xvt != TdsTypeCode.UserDefined;

    public static TypeInfo Unencrypted(TypeInfo type) =>
        new(type.UnencryptedXvt, (byte)(type.Flags & ClearEncryptedFlag), type.EncryptionWord1C, type.EncryptionByte1E, type.EncryptionByte1F, type.CollationWord);

    public static bool IsNonUnicodeOrEncryptedNonUnicode(TypeInfo type) =>
        IsNonUnicode(type.Xvt) || (IsEncrypted(type) && IsNonUnicode(type.UnencryptedXvt));

    public static bool IsEqualUptoCodePage(TypeInfo first, TypeInfo second, bool compareClearTextBit, bool checkAlias, bool compareQword, Func<int, int> codePageOfCollation)
    {
        if (first.Xvt != second.Xvt)
        {
            return false;
        }

        if (compareClearTextBit && ((first.Flags ^ second.Flags) & 1) != 0)
        {
            return false;
        }

        var ordinal = first.Ordinal ?? -1;
        var keepsLength = ordinal is TextOrdinal or ImageOrdinal or NationalTextOrdinal;
        if (!keepsLength && first.Length != second.Length)
        {
            return false;
        }

        if (ordinal is FixedPointFirst or FixedPointSecond && (first.Precision != second.Precision || first.Scale != second.Scale))
        {
            return false;
        }

        if (first.IsCharacter && !IsEqualCharacterPart(first, second, codePageOfCollation))
        {
            return false;
        }

        if ((first.Xvt is TdsTypeCode.UserDefined or TdsTypeCode.Table || (checkAlias && TypeInfoEquality.IsAliasType(first)))
            && !IsEqualLengthWord(first, second, compareQword))
        {
            return false;
        }

        if (ordinal is >= TimeFirst and <= TimeLast && first.Scale != second.Scale)
        {
            return false;
        }

        return first.Xvt != TdsTypeCode.Xml
            || (TypeInfoEquality.IsEqualCollection(first, second) && ((first.Flags ^ second.Flags) & 0x08) == 0);
    }

    public static bool Check(TypeInfo from, TypeInfo to, Func<int, int> codePageOfCollation, out EncryptionChangeReason reason)
    {
        reason = EncryptionChangeReason.None;
        var encryptedFrom = IsEncrypted(from);
        var encryptedTo = IsEncrypted(to);
        if (!encryptedFrom && !encryptedTo)
        {
            return false;
        }

        var allowed = encryptedFrom
            ? HasEnclaveBit(from) && (!encryptedTo || HasEnclaveBit(to))
            : HasEnclaveBit(to);

        if (encryptedFrom && encryptedTo)
        {
            return CheckBothEncrypted(from, to, allowed, codePageOfCollation, out reason);
        }

        if (encryptedFrom)
        {
            var unencrypted = Unencrypted(from);
            return Finish(IsEqualUptoCodePage(unencrypted, to, false, false, false, codePageOfCollation), true, allowed, out reason);
        }

        var target = Unencrypted(to);
        var targetIsBinary = IsBinaryOrNotCharacter(to, target);
        return Finish(IsEqualUptoCodePage(from, target, false, false, false, codePageOfCollation), targetIsBinary, allowed, out reason);
    }

    private static bool CheckBothEncrypted(TypeInfo from, TypeInfo to, bool allowed, Func<int, int> codePageOfCollation, out EncryptionChangeReason reason)
    {
        reason = EncryptionChangeReason.None;
        var fromUnencrypted = Unencrypted(from);
        var toUnencrypted = Unencrypted(to);
        var targetIsBinary = IsBinaryOrNotCharacter(to, toUnencrypted);
        if (((from.EncryptionByte1A ^ to.EncryptionByte1A) & 0xf) != 0)
        {
            return false;
        }

        if (EncryptionKind(from) == EncryptionKind(to) && from.EncryptionWord18 == to.EncryptionWord18 && from.Word2 == to.Word2)
        {
            return false;
        }

        return Finish(IsEqualUptoCodePage(fromUnencrypted, toUnencrypted, false, false, false, codePageOfCollation), targetIsBinary, allowed, out reason);
    }

    private static bool Finish(bool equalUnderlying, bool targetIsBinary, bool allowed, out EncryptionChangeReason reason)
    {
        reason = EncryptionChangeReason.None;
        if (!equalUnderlying)
        {
            reason = EncryptionChangeReason.UnderlyingTypesDiffer;
            return false;
        }

        if (!targetIsBinary)
        {
            reason = EncryptionChangeReason.CollationNotBinary;
            return false;
        }

        if (!allowed)
        {
            reason = EncryptionChangeReason.EnclaveNotAllowed;
            return false;
        }

        return true;
    }

    private static bool IsBinaryOrNotCharacter(TypeInfo encrypted, TypeInfo unencrypted) =>
        EncryptionKind(encrypted) == CharacterEncryptionKind || !unencrypted.IsCharacter || CollationClassification.IsBinarySortTwo(encrypted);

    private static bool IsEqualCharacterPart(TypeInfo first, TypeInfo second, Func<int, int> codePageOfCollation)
    {
        if (!second.IsCharacter)
        {
            return false;
        }

        var firstNonUnicode = IsNonUnicodeOrEncryptedNonUnicode(first);
        var secondNonUnicode = IsNonUnicodeOrEncryptedNonUnicode(second);
        if (!firstNonUnicode)
        {
            return !secondNonUnicode;
        }

        return secondNonUnicode && EncryptedCast.IsEqualCodePage(first, second, codePageOfCollation);
    }

    private static bool IsEqualLengthWord(TypeInfo first, TypeInfo second, bool compareQword)
    {
        if (first.Dword4 != second.Dword4)
        {
            return false;
        }

        if (first.Dword4 <= AliasLengthThreshold)
        {
            return true;
        }

        return first.Word2 == second.Word2 && (!compareQword || first.Qword8 == second.Qword8);
    }

    private static bool HasEnclaveBit(TypeInfo type) => (type.EncryptionByte1A & 0x80) != 0;

    private static int EncryptionKind(TypeInfo type) => (type.EncryptionByte1A >> 4) & 7;

    internal static bool IsNonUnicode(byte xvt) => xvt is TdsTypeCode.SqlChar or TdsTypeCode.VarChar or TdsTypeCode.Text;
}
