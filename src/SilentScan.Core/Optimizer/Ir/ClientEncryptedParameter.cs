namespace SilentScan.Core.Optimizer.Ir;

public readonly record struct ClientCipherMetadata(byte Algorithm, byte Kind, uint KeyId, uint KeyWord, uint KeyVersion, ulong KeyMetadataVersion, byte NormalizationVersion);

public abstract class ClientEncryptedParameterReader
{
    public const int TooManyParameters = 8003;

    public const int ParameterNameTooLong = 8005;

    public const int UnknownDataType = 8009;

    public const int UnknownTableDataType = 8032;

    public const int BadAlgorithm = 8065;

    public const int BadNormalizationVersion = 8066;

    public const int BadEncryptionKind = 8067;

    public const int KeyFieldOutOfRange = 8068;

    private const int ParameterLimit = 0x834;

    private const int NameByteLimit = 0x100;

    private const int LargestTypeOrdinal = 0x2f;

    private const byte StoredStatusBits = 0x0b;

    private const byte EncryptedStatusBit = 0x08;

    private const byte EnclaveBit = 0x80;

    private const byte EncryptedFlag = 0x10;

    private const uint LargestWord = 0xffff;

    private const uint LargestByte = 0xff;

    protected abstract bool TryGetTypeOrdinal(byte token, out int ordinal);

    protected abstract TypeInfo ReadPlainType(int ordinal);

    protected abstract bool KeyUsableInEnclave(uint keyId, uint keyWord, uint keyMetadataVersion);

    protected abstract void MarkRequestEncrypted();

    protected abstract void Raise(int errorNumber);

    public void CheckParameterCount(int alreadyRead)
    {
        if (alreadyRead >= ParameterLimit)
        {
            Raise(TooManyParameters);
        }
    }

    public void CheckNameLength(byte characters)
    {
        if (characters * 2 > NameByteLimit)
        {
            Raise(ParameterNameTooLong);
        }
    }

    public static byte StoredStatus(byte status) => (byte)(status & StoredStatusBits);

    public void CheckTypeOrdinal(int ordinal, bool tableValued)
    {
        if (ordinal > LargestTypeOrdinal)
        {
            Raise(tableValued ? UnknownTableDataType : UnknownDataType);
        }
    }

    public static bool CarriesCipherMetadata(bool columnEncryptionAcknowledged, byte storedStatus) =>
        columnEncryptionAcknowledged && (storedStatus & EncryptedStatusBit) != 0;

    public static int ValidationFailureState(int result, out int argument)
    {
        argument = result is 1 or 2 or 3 ? 1 : 3;
        return result switch
        {
            1 => 0x16,
            2 => 0x1c,
            _ => 0x17,
        };
    }

    public TypeInfo Read(TypeInfo ciphertext, byte plainTypeToken, ClientCipherMetadata metadata)
    {
        MarkRequestEncrypted();
        if (!TryGetTypeOrdinal(plainTypeToken, out var ordinal) || ordinal > LargestTypeOrdinal)
        {
            Raise(UnknownDataType);
            throw new ArgumentOutOfRangeException(nameof(plainTypeToken));
        }

        var plain = ReadPlainType(ordinal);
        if (!EncryptionSupport.IsSupported(ciphertext))
        {
            Raise(UnknownDataType);
        }

        var type = EncryptedTypeShapes.CarryingPlain(ciphertext, plain);
        if ((byte)(metadata.Algorithm - 1) > 1)
        {
            Raise(BadAlgorithm);
        }

        if ((byte)(metadata.Kind - 1) > 1)
        {
            Raise(BadEncryptionKind);
        }

        if (metadata.KeyId > LargestWord || metadata.KeyWord > LargestWord || metadata.KeyVersion > LargestByte)
        {
            Raise(KeyFieldOutOfRange);
        }

        var marker = (byte)((byte)(metadata.Kind << 4) + metadata.Algorithm);
        if (KeyUsableInEnclave(metadata.KeyId, metadata.KeyWord, unchecked((uint)metadata.KeyMetadataVersion)))
        {
            marker |= EnclaveBit;
        }

        type = type with
        {
            Qword8 = metadata.KeyMetadataVersion,
            Word2 = unchecked((ushort)metadata.KeyId),
            EncryptionWord18 = unchecked((ushort)metadata.KeyWord),
            EncryptionByte1A = marker,
            Flags = (byte)(type.Flags | EncryptedFlag),
        };
        if (metadata.NormalizationVersion != 1)
        {
            Raise(BadNormalizationVersion);
        }

        return EncryptedTypeShapes.StoredOnParameter(type);
    }
}
