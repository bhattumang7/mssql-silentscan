namespace SilentScan.Core.Optimizer.Ir;

public static class EncryptedTypeShapes
{
    private const byte EncryptedFlag = 0x10;

    private const byte ClearEncryptedFlag = 0xef;

    private const byte ClearWeakFlag = 0xbf;

    private const byte CarriedFlags = 0x12;

    private const byte WeakFlag = 0x40;

    private const byte EnclaveBit = 0x80;

    private const ushort Unlimited = 0xffff;

    private const int LargestSize = 0x1f40;

    private const byte AlgorithmWithMac = 2;

    public static TypeInfo Unencrypted(TypeInfo encrypted) =>
        TypeInfoConstruction.Init(encrypted.UnencryptedXvt) with
        {
            Flags = (byte)(encrypted.Flags & ClearEncryptedFlag),
            CollationWord = encrypted.CollationWord,
            Length = encrypted.EncryptionWord1C,
            Precision = encrypted.EncryptionByte1E,
            Scale = encrypted.EncryptionByte1F,
        };

    public static ushort ColumnSize(byte plainXvt, ushort plainLength, byte algorithm)
    {
        int blocks;
        switch (plainXvt)
        {
            case TdsTypeCode.SqlVariant:
            case TdsTypeCode.UserDefined:
            case TdsTypeCode.Xml:
                blocks = 0;
                break;
            case TdsTypeCode.VarBinary:
            case TdsTypeCode.VarChar:
            case TdsTypeCode.Binary:
            case TdsTypeCode.SqlChar:
            case TdsTypeCode.NVarChar:
            case TdsTypeCode.NChar:
                if (plainLength == Unlimited)
                {
                    return Unlimited;
                }

                blocks = (plainLength >> 4) + 1;
                break;
            default:
                blocks = 2;
                break;
        }

        var size = (ushort)((blocks << 4) + 0x11);
        if (algorithm == AlgorithmWithMac)
        {
            size = (ushort)(size + 0x20);
        }

        return size > LargestSize ? Unlimited : size;
    }

    public static TypeInfo Encrypted(TypeInfo plain, ushort keyWord, long keyIdentity, bool enclave, byte kind, byte algorithm, int keyId)
    {
        var marker = (byte)((kind * 0x10) + algorithm);
        return TypeInfoConstruction.Init(TdsTypeCode.VarBinary) with
        {
            Length = ColumnSize(plain.Xvt, plain.Length, algorithm),
            Flags = (byte)((plain.Flags & ClearWeakFlag) | CarriedFlags | EncryptedFlag),
            CollationWord = plain.CollationWord,
            UnencryptedXvt = plain.Xvt,
            EncryptionWord1C = plain.Length,
            EncryptionByte1E = plain.Precision,
            EncryptionByte1F = plain.Scale,
            EncryptionWord18 = keyWord,
            Qword8 = unchecked((ulong)keyIdentity),
            EncryptionByte1A = enclave ? (byte)(marker | EnclaveBit) : marker,
            Word2 = unchecked((ushort)keyId),
        };
    }

    public static TypeInfo CarryingPlain(TypeInfo ciphertext, TypeInfo plain) =>
        ciphertext with
        {
            UnencryptedXvt = plain.Xvt,
            EncryptionByte1A = 0,
            EncryptionWord18 = 0,
            Flags = (byte)(ciphertext.Flags | CarriedFlags),
            CollationWord = plain.CollationWord,
            EncryptionWord1C = plain.Length,
            EncryptionByte1E = plain.Precision,
            EncryptionByte1F = plain.Scale,
        };

    public static TypeInfo StoredOnParameter(TypeInfo type) =>
        (type.Flags & WeakFlag) != 0 && type.Xvt != TdsTypeCode.UserDefined
            ? type with { Flags = (byte)(type.Flags & ClearWeakFlag), EncryptionByte1A = 0 }
            : type;
}
