using SilentScan.Core.Rules;

namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct TypeInfo(byte Xvt, byte Flags, ushort Length, byte Precision, byte Scale, int CollationWord)
{
    public const ushort UnlimitedLength = 0xffff;

    public ushort Word2 { get; init; }

    public uint Dword4 { get; init; }

    public ulong Qword8 { get; init; }

    public ushort EncryptionWord18 { get; init; }

    public byte EncryptionByte1A { get; init; }

    public byte UnencryptedXvt { get; init; }

    public ushort EncryptionWord1C { get; init; }

    public byte EncryptionByte1E { get; init; }

    public byte EncryptionByte1F { get; init; }

    public uint CollectionWord10 => Length | ((uint)Precision << 16) | ((uint)Scale << 24);

    private static readonly Dictionary<byte, int> OrdinalByXvt = new()
    {
        [0x00] = 0,
        [0x01] = 28,
        [0x1f] = 0,
        [0xf2] = 30,
        [0xf3] = 35,
        [0xfa] = 25,
        [TdsTypeCode.Image] = ConversionTables.Image,
        [TdsTypeCode.Text] = ConversionTables.Text,
        [TdsTypeCode.UniqueIdentifier] = ConversionTables.UniqueIdentifier,
        [TdsTypeCode.Date] = ConversionTables.Date,
        [TdsTypeCode.Time] = ConversionTables.Time,
        [TdsTypeCode.DateTime2] = ConversionTables.DateTime2,
        [TdsTypeCode.DateTimeOffset] = ConversionTables.DateTimeOffset,
        [TdsTypeCode.TinyInt] = ConversionTables.Tinyint,
        [TdsTypeCode.SmallInt] = ConversionTables.Smallint,
        [TdsTypeCode.SqlInt] = ConversionTables.Int,
        [TdsTypeCode.SmallDateTime] = ConversionTables.SmallDateTime,
        [TdsTypeCode.Real] = ConversionTables.Real,
        [TdsTypeCode.Money] = ConversionTables.Money,
        [TdsTypeCode.DateTime] = ConversionTables.DateTime,
        [TdsTypeCode.SqlFloat] = ConversionTables.Float,
        [TdsTypeCode.SqlVariant] = ConversionTables.SqlVariant,
        [TdsTypeCode.NText] = ConversionTables.NText,
        [TdsTypeCode.Bit] = ConversionTables.Bit,
        [TdsTypeCode.SqlDecimal] = ConversionTables.Decimal,
        [TdsTypeCode.Numeric] = ConversionTables.Numeric,
        [TdsTypeCode.SmallMoney] = ConversionTables.SmallMoney,
        [TdsTypeCode.BigInt] = ConversionTables.Bigint,
        [TdsTypeCode.VarBinary] = ConversionTables.VarBinary,
        [TdsTypeCode.VarChar] = ConversionTables.VarChar,
        [TdsTypeCode.Binary] = ConversionTables.Binary,
        [TdsTypeCode.SqlChar] = ConversionTables.Char,
        [TdsTypeCode.Timestamp] = ConversionTables.Timestamp,
        [TdsTypeCode.NVarChar] = ConversionTables.NVarChar,
        [TdsTypeCode.NChar] = ConversionTables.NChar,
        [TdsTypeCode.UserDefined] = ConversionTables.UserDefined,
        [TdsTypeCode.Xml] = ConversionTables.Xml,
        [TdsTypeCode.Json] = ConversionTables.Json,
    };

    public int? Ordinal => OrdinalByXvt.TryGetValue(Xvt, out var ordinal) ? ordinal : null;

    public bool IsLimitedString => Ordinal is { } o && ConversionTables.IsString(o) && Length != UnlimitedLength;

    public bool IsLimitedWideString => Ordinal is { } o && ConversionTables.IsWideString(o) && Length != UnlimitedLength;

    public bool IsCharacter => Xvt is TdsTypeCode.VarChar or TdsTypeCode.SqlChar or TdsTypeCode.NVarChar or TdsTypeCode.NChar or TdsTypeCode.Text or TdsTypeCode.NText;
}
