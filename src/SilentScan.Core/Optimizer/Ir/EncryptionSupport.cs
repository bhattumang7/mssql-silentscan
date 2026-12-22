namespace SilentScan.Core.Optimizer.Ir;

public static class EncryptionSupport
{
    private const uint BuiltInTypeIdLimit = 0xff;

    private const byte WeakFlag = 0x40;

    private const byte RandomizedMarker = 0x20;

    private static readonly byte[] UnsupportedTypes =
    [
        0x01,
        0x22,
        0x23,
        0x62,
        0x63,
        0xbd,
        TdsTypeCode.UserDefined,
        TdsTypeCode.Xml,
        0xf2,
        TdsTypeCode.Table,
        0xf4,
        0xfa,
    ];

    public static bool IsSupported(TypeInfo type)
    {
        if (type.Dword4 > BuiltInTypeIdLimit || Array.IndexOf(UnsupportedTypes, type.Xvt) >= 0)
        {
            return false;
        }

        return !(type.Xvt == TdsTypeCode.VarBinary && type.Dword4 == BuiltInTypeIdLimit);
    }

    public static TypeInfo ForDeclaredVariable(TypeInfo type, bool parameterMapPresent, bool tableVariable)
    {
        if (parameterMapPresent || tableVariable || !IsSupported(type))
        {
            return type;
        }

        return type with { Flags = (byte)(type.Flags | WeakFlag), EncryptionByte1A = RandomizedMarker };
    }

    public static EncryptionMetadata DescriptorOfVariable(TypeInfo declared) =>
        (declared.Flags & WeakFlag) != 0 ? EncryptionMetadata.FromType(declared) : EncryptionMetadata.Plaintext;
}
