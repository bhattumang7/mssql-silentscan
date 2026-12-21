using SilentScan.Core.Rules;

namespace SilentScan.Core.Optimizer.Ir;

public enum EncryptedCastRaise
{
    None = 0,
    EncryptionStateMismatch = 1,
    EncryptionDetailsMismatch = 2,
}

public static class EncryptedCast
{
    public const int NotAllowed = 0;

    public const int ImplicitAllowed = 2;

    private const byte NullTypeCode = 0x1f;

    private const byte IgnoreDifferencesFlag = 0x40;

    private const byte EncryptedFlag = 0x10;

    private const byte ClearTextFlag = 0x02;

    private const int CollationUnset = -1;

    private const ushort UnlimitedLength = 0xffff;

    private const int OrdinalCount = 37;

    private const string StringOrBinaryOrdinals = "0000000000001101100000000000000000000";

    private const string StringOrWideStringOrBinaryOrdinals = "0000000000001111110000000000000000000";

    private const string NonUnicodeOrdinals = "0000000000000100100000100000000000000";

    private static readonly string[] CastRows =
    [
        "2222222222222222222222222022022222202",
        "0220000020000000000000000000000000000",
        "0020000020000000000000000000000000000",
        "0002000000000000000000000000000000000",
        "0000200000000000000000000000000000000",
        "0000020000000000000000000000000000000",
        "0220002220000000000000000000000000000",
        "0220000220000000000000000000000000000",
        "0000000020000000000000000000000000000",
        "0000000002000000000000000000000000000",
        "0000000000220000000000000000000000000",
        "0000000000220000000000000000000000000",
        "0000000000002002000000000000000000000",
        "0000000000000200200000000000000000000",
        "0000000000000020020000000000000000000",
        "0000000000002002000000000000000000000",
        "0000000000000200200000000000000000000",
        "0000000000000020020000000000000000000",
        "0000000000000000002000000000000000000",
        "0000000000000000000200000000000000000",
        "0000020000000000000020000000000000000",
        "0000000000000000000000000000000000000",
        "0000000000000000000000000000000000000",
        "0000000000000000000000000000000000000",
        "0000000000000000000000000000000000000",
        "0000000000000000000000000000000000000",
        "0000000000000000000000000000000000000",
        "0000000000000000000000000000000000000",
        "0000000000000000000000000000000000000",
        "0000000000000000000000000000000000000",
        "0000000000000000000000000000000000000",
        "0000000000000000000000000000000200000",
        "0000000000000000000000000000000020000",
        "0000000000000000000000000000000002000",
        "0000000000000000000000000000000000200",
        "0000000000000000000000000000000000000",
        "0000000000000000000000000000000000000",
    ];

    public static int Check(TypeInfo from, TypeInfo to, bool raise, Func<int, int> codePageOfCollation, out EncryptedCastRaise reason)
    {
        reason = EncryptedCastRaise.None;
        if (from.Xvt == NullTypeCode || to.Xvt == NullTypeCode)
        {
            return ImplicitAllowed;
        }

        if (IgnoresDifferences(from) || IgnoresDifferences(to))
        {
            return ImplicitAllowed;
        }

        if (IsEncrypted(from) != IsEncrypted(to))
        {
            reason = raise ? EncryptedCastRaise.EncryptionStateMismatch : EncryptedCastRaise.None;
            return NotAllowed;
        }

        if (((from.Flags & ClearTextFlag) == 0 && Has(StringOrBinaryOrdinals, OrdinalOf(from.Xvt)))
            || ((to.Flags & ClearTextFlag) == 0 && Has(StringOrBinaryOrdinals, OrdinalOf(to.Xvt))))
        {
            return NotAllowed;
        }

        if (!HaveEqualEncryptionDetails(from, to))
        {
            reason = raise ? EncryptedCastRaise.EncryptionDetailsMismatch : EncryptedCastRaise.None;
            return NotAllowed;
        }

        var fromOrdinal = OrdinalOf(from.UnencryptedXvt);
        var toOrdinal = OrdinalOf(to.UnencryptedXvt);
        var allowed = CastRows[fromOrdinal][toOrdinal] - '0';
        if (allowed != ImplicitAllowed)
        {
            return allowed;
        }

        if (Has(StringOrWideStringOrBinaryOrdinals, fromOrdinal))
        {
            if (Has(NonUnicodeOrdinals, fromOrdinal) && !IsEqualCodePage(from, to, codePageOfCollation))
            {
                return NotAllowed;
            }

            return MaxDataLengthUnencrypted(to) < MaxDataLengthUnencrypted(from) ? NotAllowed : ImplicitAllowed;
        }

        if (fromOrdinal is ConversionTables.Decimal or ConversionTables.Numeric)
        {
            return ScaleUnencrypted(from) == ScaleUnencrypted(to) && PrecisionUnencrypted(from) == PrecisionUnencrypted(to) ? ImplicitAllowed : NotAllowed;
        }

        if (!ConversionTables.IsVariableTime(fromOrdinal))
        {
            return ImplicitAllowed;
        }

        return ScaleUnencrypted(from) > ScaleUnencrypted(to) ? NotAllowed : ImplicitAllowed;
    }

    public static int PrecisionUnencrypted(TypeInfo type) => IsCollectionOrUdt(type.UnencryptedXvt) ? 0 : type.EncryptionByte1E;

    public static int ScaleUnencrypted(TypeInfo type) => IsCollectionOrUdt(type.UnencryptedXvt) ? 0 : type.EncryptionByte1F;

    public static ushort MaxDataLengthUnencrypted(TypeInfo type)
    {
        if (type.EncryptionWord1C == UnlimitedLength)
        {
            return UnlimitedLength;
        }

        var ordinal = OrdinalOf(type.UnencryptedXvt);
        return ConversionTables.IsLargeObject(ordinal) ? UnlimitedLength : type.EncryptionWord1C;
    }

    public static bool IsEqualCodePage(TypeInfo first, TypeInfo second, Func<int, int> codePageOfCollation) =>
        first.CollationWord != CollationUnset
        && second.CollationWord != CollationUnset
        && codePageOfCollation(first.CollationWord) == codePageOfCollation(second.CollationWord);

    private static bool HaveEqualEncryptionDetails(TypeInfo from, TypeInfo to) =>
        from.EncryptionWord18 == to.EncryptionWord18
        && from.Qword8 == to.Qword8
        && from.Word2 == to.Word2
        && ((from.EncryptionByte1A ^ to.EncryptionByte1A) & 0xf) == 0
        && ((from.EncryptionByte1A >> 4) & 7) == ((to.EncryptionByte1A >> 4) & 7);

    private static bool IsCollectionOrUdt(byte xvt) => xvt is TdsTypeCode.UserDefined or TdsTypeCode.Xml;

    private static bool IgnoresDifferences(TypeInfo type) => (type.Flags & IgnoreDifferencesFlag) != 0 && type.Xvt != TdsTypeCode.UserDefined;

    private static bool IsEncrypted(TypeInfo type) => (type.Flags & EncryptedFlag) != 0 && type.Xvt != TdsTypeCode.UserDefined;

    private static bool Has(string flags, int ordinal) => ordinal >= 0 && ordinal < OrdinalCount && flags[ordinal] == '1';

    private static int OrdinalOf(byte xvt) => new TypeInfo(xvt, 0, 0, 0, 0, 0).Ordinal ?? 0;
}
