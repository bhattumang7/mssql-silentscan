namespace SilentScan.Core.Optimizer.Ir;

public static class TdsTypeCode
{
    public const byte Image = 0x22;
    public const byte Text = 0x23;

    public const byte Table = 0xf3;
    public const byte UniqueIdentifier = 0x24;
    public const byte Date = 0x28;
    public const byte Time = 0x29;
    public const byte DateTime2 = 0x2a;
    public const byte DateTimeOffset = 0x2b;
    public const byte TinyInt = 0x30;
    public const byte SmallInt = 0x34;
    public const byte SqlInt = 0x38;
    public const byte SmallDateTime = 0x3a;
    public const byte Real = 0x3b;
    public const byte Money = 0x3c;
    public const byte DateTime = 0x3d;
    public const byte SqlFloat = 0x3e;
    public const byte SqlVariant = 0x62;
    public const byte NText = 0x63;
    public const byte Bit = 0x68;
    public const byte SqlDecimal = 0x6a;
    public const byte Numeric = 0x6c;
    public const byte SmallMoney = 0x7a;
    public const byte BigInt = 0x7f;
    public const byte VarBinary = 0xa5;
    public const byte VarChar = 0xa7;
    public const byte Binary = 0xad;
    public const byte SqlChar = 0xaf;
    public const byte Timestamp = 0xbd;
    public const byte NVarChar = 0xe7;
    public const byte NChar = 0xef;
    public const byte UserDefined = 0xf0;
    public const byte Xml = 0xf1;
    public const byte Json = 0xf4;
}
