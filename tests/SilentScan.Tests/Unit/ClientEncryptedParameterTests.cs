using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class ClientEncryptedParameterTests
{
    private sealed class Reader : ClientEncryptedParameterReader
    {
        public int Ordinal { get; init; } = 7;

        public bool Known { get; init; } = true;

        public bool Enclave { get; init; }

        public List<int> Errors { get; } = [];

        public bool Marked { get; private set; }

        protected override bool TryGetTypeOrdinal(byte token, out int ordinal)
        {
            ordinal = Ordinal;
            return Known;
        }

        protected override TypeInfo ReadPlainType(int ordinal) => new(TdsTypeCode.SqlDecimal, 0, 9, 10, 2, 7);

        protected override bool KeyUsableInEnclave(uint keyId, uint keyWord, uint keyMetadataVersion) => Enclave;

        protected override void MarkRequestEncrypted() => Marked = true;

        protected override void Raise(int errorNumber) => Errors.Add(errorNumber);
    }

    private static readonly TypeInfo Cipher = new(TdsTypeCode.VarBinary, 0x01, 100, 0, 0, 0) { Dword4 = 0xa5 };

    private static readonly ClientCipherMetadata Good = new(2, 1, 0xffff, 0xffff, 0xff, 12, 1);

    [Theory]
    [InlineData(false, 0x12)]
    [InlineData(true, 0x92)]
    public void TheParameterGetsTheExactEncryptedType(bool enclave, int marker)
    {
        var reader = new Reader { Enclave = enclave };
        var type = reader.Read(Cipher, 0x6a, Good);
        Assert.Empty(reader.Errors);
        Assert.True(reader.Marked);
        Assert.Equal(0x13, type.Flags);
        Assert.Equal(marker, type.EncryptionByte1A);
        Assert.Equal((ushort)0xffff, type.Word2);
        Assert.Equal((ushort)0xffff, type.EncryptionWord18);
        Assert.Equal(12ul, type.Qword8);
        Assert.Equal(TdsTypeCode.SqlDecimal, type.UnencryptedXvt);
        Assert.Equal((ushort)9, type.EncryptionWord1C);
        Assert.Equal(10, type.EncryptionByte1E);
        Assert.Equal(2, type.EncryptionByte1F);
        Assert.Equal(7, type.CollationWord);
    }

    [Theory]
    [InlineData(0, 1, 1u, 1u, 1u, 1, 8065)]
    [InlineData(3, 1, 1u, 1u, 1u, 1, 8065)]
    [InlineData(1, 0, 1u, 1u, 1u, 1, 8067)]
    [InlineData(1, 3, 1u, 1u, 1u, 1, 8067)]
    [InlineData(1, 2, 0x10000u, 1u, 1u, 1, 8068)]
    [InlineData(1, 2, 1u, 0x10000u, 1u, 1, 8068)]
    [InlineData(1, 2, 1u, 1u, 0x100u, 1, 8068)]
    [InlineData(1, 2, 1u, 1u, 1u, 2, 8066)]
    public void BadMetadataRaises(byte algorithm, byte kind, uint keyId, uint keyWord, uint version, byte normalization, int number)
    {
        var reader = new Reader();
        reader.Read(Cipher, 0, new ClientCipherMetadata(algorithm, kind, keyId, keyWord, version, 1, normalization));
        Assert.Equal([number], reader.Errors);
    }

    [Fact]
    public void AnUnsupportedCiphertextTypeRaises()
    {
        var reader = new Reader();
        reader.Read(Cipher with { Xvt = TdsTypeCode.Xml }, 0, Good);
        Assert.Equal([8009], reader.Errors);
    }

    [Theory]
    [InlineData(false, 7)]
    [InlineData(true, 0x30)]
    public void AnUnknownPlainTypeTokenRaisesAndStops(bool known, int ordinal)
    {
        var reader = new Reader { Known = known, Ordinal = ordinal };
        Assert.Throws<ArgumentOutOfRangeException>(() => reader.Read(Cipher, 0, Good));
        Assert.Equal([8009], reader.Errors);
    }

    [Theory]
    [InlineData(2099, 0)]
    [InlineData(2100, 8003)]
    public void TheParameterCountIsLimited(int alreadyRead, int number)
    {
        var reader = new Reader();
        reader.CheckParameterCount(alreadyRead);
        Assert.Equal(number == 0 ? [] : [number], reader.Errors);
    }

    [Theory]
    [InlineData(128, 0)]
    [InlineData(129, 8005)]
    public void TheNameLengthIsLimited(byte characters, int number)
    {
        var reader = new Reader();
        reader.CheckNameLength(characters);
        Assert.Equal(number == 0 ? [] : [number], reader.Errors);
    }

    [Theory]
    [InlineData(0x2f, false, 0)]
    [InlineData(0x30, false, 8009)]
    [InlineData(0x30, true, 8032)]
    public void TheTypeOrdinalIsLimited(int ordinal, bool table, int number)
    {
        var reader = new Reader();
        reader.CheckTypeOrdinal(ordinal, table);
        Assert.Equal(number == 0 ? [] : [number], reader.Errors);
    }

    [Theory]
    [InlineData(true, 0xff, true)]
    [InlineData(true, 0xf7, false)]
    [InlineData(false, 0xff, false)]
    public void MetadataFollowsOnlyWhenAcknowledgedAndFlagged(bool acknowledged, byte status, bool expected)
    {
        Assert.Equal((byte)(status & 0x0b), ClientEncryptedParameterReader.StoredStatus(status));
        Assert.Equal(expected, ClientEncryptedParameterReader.CarriesCipherMetadata(acknowledged, ClientEncryptedParameterReader.StoredStatus(status)));
    }

    [Theory]
    [InlineData(1, 0x16, 1)]
    [InlineData(2, 0x1c, 1)]
    [InlineData(3, 0x17, 1)]
    [InlineData(4, 0x17, 3)]
    public void ValidationFailuresMapToStates(int result, int state, int argument)
    {
        Assert.Equal(state, ClientEncryptedParameterReader.ValidationFailureState(result, out var actual));
        Assert.Equal(argument, actual);
    }
}
