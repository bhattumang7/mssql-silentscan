namespace SilentScan.Core.Optimizer.Ir;

public static class IntrinsicTypeShapes
{
    public const uint VectorMarker = 0xff;

    private const byte NotNullBit = 1;

    private const byte ForceTrimBit = 4;

    private const byte EncryptedBit = 0x10;

    private const byte JsonBit = 0x20;

    private const ushort VariantLength = 0x1f50;

    private const int SurrogateShift = 8;

    private const int VersionShift = 0x11;

    private const int VersionMask = 0x7f;

    private const int VariationSelectorVersion = 3;

    private const uint Utf8Bit = 0x80;

    private const uint CaseInsensitiveBit = 0x1000;

    public static bool IsNotNull(TypeInfo type) => (type.Flags & NotNullBit) != 0;

    public static TypeInfo ClearNotNull(TypeInfo type) => type with { Flags = (byte)(type.Flags & ~NotNullBit) };

    public static TypeInfo MarkJson(TypeInfo type) => type with { Flags = (byte)(type.Flags | JsonBit) };

    public static bool IsStringOrBinaryFamily(byte xvt) =>
        xvt is TdsTypeCode.VarBinary or TdsTypeCode.VarChar or TdsTypeCode.Binary or TdsTypeCode.SqlChar or TdsTypeCode.NVarChar or TdsTypeCode.NChar;

    public static bool IsUnlimited(TypeInfo type) => HeldStringLength.IsUnlimitedStringOrBinary(type);

    public static bool IsLimited(TypeInfo type) => IsStringOrBinaryFamily(type.Xvt) && type.Length != TypeInfo.UnlimitedLength;

    public static bool IsNarrowString(byte xvt) => xvt is TdsTypeCode.VarChar or TdsTypeCode.SqlChar;

    public static bool IsNationalString(byte xvt) => xvt is TdsTypeCode.NVarChar or TdsTypeCode.NChar;

    public static bool IsUnicodeFamily(byte xvt) => xvt is TdsTypeCode.NText or TdsTypeCode.NVarChar or TdsTypeCode.NChar;

    public static bool IsUnlimitedNarrow(TypeInfo type) => IsNarrowString(type.Xvt) && type.Length == TypeInfo.UnlimitedLength;

    public static bool IsUnlimitedNational(TypeInfo type) => IsNationalString(type.Xvt) && type.Length == TypeInfo.UnlimitedLength;

    public static bool IsUnlimitedBinary(TypeInfo type) =>
        type.Xvt is TdsTypeCode.VarBinary or TdsTypeCode.Binary && type.Length == TypeInfo.UnlimitedLength;

    public static bool IsStringColumnType(byte xvt) => IsNarrowString(xvt) || IsNationalString(xvt);

    public static bool IsLimitedCharacterString(TypeInfo type) => IsStringColumnType(type.Xvt) && type.Length != TypeInfo.UnlimitedLength;

    public static bool IsCharacterType(byte xvt) => IsStringColumnType(xvt) || xvt is TdsTypeCode.Text or TdsTypeCode.NText;

    public static bool IsVarTime(byte xvt) => xvt is TdsTypeCode.Time or TdsTypeCode.DateTime2 or TdsTypeCode.DateTimeOffset;

    public static bool IsDateOrTime(byte xvt) =>
        IsVarTime(xvt) || xvt is TdsTypeCode.Date or TdsTypeCode.SmallDateTime or TdsTypeCode.DateTime;

    public static int MaxBytes(TypeInfo type) => SafeConversion.MaxLength(type);

    public static TypeInfo WithLength(TypeInfo type, int length) => HeldStringLength.SetLength(type, length);

    public static TypeInfo WithCollation(TypeInfo type, int collationWord) =>
        TypeInfoConstruction.IsCharacterOrEncryptedCharacter(type) ? type with { CollationWord = collationWord } : type;

    public static int CollationOf(TypeInfo type) => type.Xvt is TdsTypeCode.UserDefined or TdsTypeCode.Xml ? 0 : type.CollationWord;

    public static TypeInfo SetVariable(TypeInfo type)
    {
        var xvt = type.Xvt switch
        {
            TdsTypeCode.Binary => TdsTypeCode.VarBinary,
            TdsTypeCode.SqlChar => TdsTypeCode.VarChar,
            TdsTypeCode.NChar => TdsTypeCode.NVarChar,
            _ => type.Xvt,
        };
        return type with { Xvt = xvt, Dword4 = xvt };
    }

    public static bool IsSurrogateAware(int collationWord) => (((uint)collationWord >> SurrogateShift) & 1) != 0;

    public static bool IsVariationSelectorAware(int collationWord) =>
        IsSurrogateAware(collationWord) && (((uint)collationWord >> VersionShift) & VersionMask) == VariationSelectorVersion;

    public static bool IsUtf8(int collationWord) => ((uint)collationWord & Utf8Bit) != 0;

    public static bool IsCaseInsensitive(int collationWord) => ((uint)collationWord & CaseInsensitiveBit) != 0;

    public static TypeInfo ForceTrimOn(TypeInfo type) =>
        IsTrimmable(type.Xvt) && (type.Flags & EncryptedBit) == 0 ? type with { Flags = (byte)(type.Flags | ForceTrimBit) } : type;

    public static TypeInfo ForceTrimOff(TypeInfo type) =>
        IsTrimmable(type.Xvt) ? type with { Flags = (byte)(type.Flags & ~ForceTrimBit) } : type;

    public static bool KeepsNoTrim(TypeInfo type) => (type.Flags & 2) != 0 || !IsTrimmable(type.Xvt);

    public static TypeInfo WithMaxLength(byte xvt, bool nullable, int maxLength)
    {
        var length = maxLength;
        if (length == 0 && IsStringOrBinaryFamily(xvt))
        {
            length = IsNationalString(xvt) ? 2 : 1;
        }

        var built = TypeInfoConstruction.Create(xvt, nullable) with { Length = (ushort)length };
        return xvt == TdsTypeCode.SqlVariant ? built with { Length = VariantLength } : built;
    }

    public static TypeInfo WithMaxLengthAndCollation(byte xvt, bool nullable, int maxLength, int collationWord)
    {
        var built = WithMaxLength(xvt, nullable, maxLength);
        return IsCharacterType(xvt) ? built with { CollationWord = collationWord } : built;
    }

    public static TypeInfo ConcatenationResult(TypeInfo current, bool nullable, int maxLength)
    {
        var built = WithMaxLength(current.Xvt, nullable, maxLength);
        if (IsCharacterType(current.Xvt) && TypeInfoConstruction.IsCharacterOrEncryptedCharacter(built))
        {
            built = built with { CollationWord = current.CollationWord };
        }

        return current.Dword4 == VectorMarker ? built with { Dword4 = VectorMarker } : built;
    }

    private static bool IsTrimmable(byte xvt) =>
        xvt is TdsTypeCode.VarBinary or TdsTypeCode.VarChar or TdsTypeCode.Binary or TdsTypeCode.SqlChar;
}
