namespace SilentScan.Core.Optimizer.Ir;

public static class TypeInfoConstruction
{
    private const byte NotNullFlag = 1;

    private const byte EncryptedFlag = 0x10;

    private const int PrecisionTableSize = 41;

    private const int MaxTimeScale = 7;

    private static readonly byte[] LengthFromPrecision = BuildLengthFromPrecision();

    private static readonly byte[][] TimeLengthAndPrecision =
    [
        [3, 8, 3, 10, 3, 11, 4, 12, 4, 13, 5, 14, 5, 15, 5, 16],
        [6, 19, 6, 21, 6, 22, 7, 23, 7, 24, 8, 25, 8, 26, 8, 27],
        [8, 26, 8, 28, 8, 29, 9, 30, 9, 31, 10, 32, 10, 33, 10, 34],
    ];

    public static TypeInfo Init(byte xvt)
    {
        var withDefaults = xvt is not (TdsTypeCode.UserDefined or TdsTypeCode.Xml);
        var probe = new TypeInfo(xvt, 0, 0, 0, 0, 0);
        var length = withDefaults ? DefaultLengthOf(xvt) : (ushort)0;
        var precision = withDefaults ? (byte)SafeConversion.DefaultPrecisionOf(probe) : (byte)0;
        var scale = withDefaults ? (byte)SafeConversion.DefaultScaleOf(probe) : (byte)0;
        return new TypeInfo(xvt, 0, length, precision, scale, 0) { Dword4 = xvt, Qword8 = ulong.MaxValue };
    }

    public static TypeInfo Create(byte xvt, bool nullable) => WithNullability(Init(xvt), nullable);

    public static TypeInfo CreateWithPrecision(byte xvt, bool nullable, byte precision, byte scale)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(precision, PrecisionTableSize);
        var lengthByPrecision = LengthFromPrecision[precision];
        var held = InitWithMaxLength(xvt, lengthByPrecision);
        return WithNullability(held with { Precision = precision, Scale = scale }, nullable);
    }

    public static TypeInfo CreateWithTimeScale(byte xvt, bool nullable, byte scale)
    {
        ArgumentOutOfRangeException.ThrowIfGreaterThan(scale, MaxTimeScale);
        var init = WithNullability(Init(xvt), nullable);
        var row = xvt switch
        {
            TdsTypeCode.Time => TimeLengthAndPrecision[0],
            TdsTypeCode.DateTime2 => TimeLengthAndPrecision[1],
            TdsTypeCode.DateTimeOffset => TimeLengthAndPrecision[2],
            _ => throw new ArgumentOutOfRangeException(nameof(xvt)),
        };
        return init with { Length = row[scale * 2], Precision = row[(scale * 2) + 1], Scale = scale };
    }

    public static TypeInfo CreateWithCollation(byte xvt, bool nullable, int collationWord)
    {
        var created = Create(xvt, nullable);
        return IsCharacter(created) ? created with { CollationWord = collationWord } : created;
    }

    public static ushort DefaultLengthOf(byte xvt) => xvt switch
    {
        TdsTypeCode.Image or TdsTypeCode.Text or TdsTypeCode.UniqueIdentifier or TdsTypeCode.NText => 0x10,
        TdsTypeCode.Date => 3,
        TdsTypeCode.Time => 5,
        TdsTypeCode.DateTime2 => 8,
        TdsTypeCode.DateTimeOffset => 10,
        TdsTypeCode.TinyInt or TdsTypeCode.Bit => 1,
        TdsTypeCode.SmallInt => 2,
        TdsTypeCode.SqlInt or TdsTypeCode.SmallDateTime or TdsTypeCode.Real or TdsTypeCode.SmallMoney or 0xfa => 4,
        TdsTypeCode.Money or TdsTypeCode.DateTime or TdsTypeCode.SqlFloat or TdsTypeCode.BigInt or TdsTypeCode.Timestamp or TdsTypeCode.Table => 8,
        TdsTypeCode.SqlVariant => 0x1f50,
        TdsTypeCode.SqlDecimal or TdsTypeCode.Numeric => 9,
        TdsTypeCode.VarBinary or TdsTypeCode.VarChar or TdsTypeCode.Binary or TdsTypeCode.SqlChar => 1,
        TdsTypeCode.NVarChar or TdsTypeCode.NChar => 2,
        TdsTypeCode.Xml or TdsTypeCode.Json => TypeInfo.UnlimitedLength,
        _ => 0,
    };

    private static TypeInfo InitWithMaxLength(byte xvt, int maxLength)
    {
        var probe = new TypeInfo(xvt, 0, 0, 0, 0, 0);
        var length = maxLength;
        if (length == 0 && probe.Ordinal is { } ordinal && ordinal is >= 0x0c and <= 0x11)
        {
            length = ordinal is 0x0e or 0x11 ? 2 : 1;
        }

        var precision = xvt == TdsTypeCode.UserDefined ? (byte)0 : (byte)SafeConversion.DefaultPrecisionOf(probe);
        var scale = xvt == TdsTypeCode.UserDefined ? (byte)0 : (byte)SafeConversion.DefaultScaleOf(probe);
        return new TypeInfo(xvt, 0, (ushort)length, precision, scale, 0) { Dword4 = xvt, Qword8 = ulong.MaxValue };
    }

    private static TypeInfo WithNullability(TypeInfo type, bool nullable) =>
        nullable ? type : type with { Flags = (byte)(type.Flags | NotNullFlag) };

    public static bool IsCharacterOrEncryptedCharacter(TypeInfo type) =>
        IsCharacter(type) || ((type.Flags & EncryptedFlag) != 0 && type.Xvt != TdsTypeCode.UserDefined && IsCharacter(new TypeInfo(type.UnencryptedXvt, 0, 0, 0, 0, 0)));

    private static bool IsCharacter(TypeInfo type) =>
        type.Xvt is TdsTypeCode.VarChar or TdsTypeCode.SqlChar or TdsTypeCode.NVarChar or TdsTypeCode.NChar or TdsTypeCode.Text or TdsTypeCode.NText;

    private static byte[] BuildLengthFromPrecision()
    {
        var table = new byte[PrecisionTableSize];
        for (var precision = 1; precision < PrecisionTableSize; precision++)
        {
            table[precision] = precision switch
            {
                <= 9 => 5,
                <= 19 => 9,
                <= 28 => 13,
                <= 38 => 17,
                _ => 0,
            };
        }

        return table;
    }
}
