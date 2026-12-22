using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class EncryptedTypeShapesTests
{
    [Theory]
    [InlineData(TdsTypeCode.SqlVariant, 100, 1, 0x11)]
    [InlineData(TdsTypeCode.UserDefined, 100, 1, 0x11)]
    [InlineData(TdsTypeCode.Xml, 100, 1, 0x11)]
    [InlineData(TdsTypeCode.SqlInt, 4, 1, 0x31)]
    [InlineData(TdsTypeCode.VarBinary, 15, 1, 0x21)]
    [InlineData(TdsTypeCode.VarChar, 16, 1, 0x31)]
    [InlineData(TdsTypeCode.Binary, 15, 1, 0x21)]
    [InlineData(TdsTypeCode.SqlChar, 15, 1, 0x21)]
    [InlineData(TdsTypeCode.NVarChar, 15, 1, 0x21)]
    [InlineData(TdsTypeCode.NChar, 15, 2, 0x41)]
    [InlineData(TdsTypeCode.VarChar, 0xffff, 1, 0xffff)]
    [InlineData(TdsTypeCode.SqlInt, 0xffff, 1, 0x31)]
    [InlineData(TdsTypeCode.VarChar, 7951, 1, 0x1f21)]
    [InlineData(TdsTypeCode.VarChar, 7936, 2, 0xffff)]
    [InlineData(TdsTypeCode.VarChar, 8000, 1, 0xffff)]
    [InlineData(TdsTypeCode.VarChar, 0xfff0, 1, 0x11)]
    public void ColumnSizeFollowsTheTypeLengthAndAlgorithm(byte xvt, int length, byte algorithm, int expected) =>
        Assert.Equal((ushort)expected, EncryptedTypeShapes.ColumnSize(xvt, (ushort)length, algorithm));

    [Theory]
    [InlineData(false, 0x21)]
    [InlineData(true, 0xa1)]
    public void EncryptedCarriesThePlainTypeAndKey(bool enclave, int marker)
    {
        var plain = new TypeInfo(TdsTypeCode.SqlDecimal, 0x41, 9, 10, 2, 7);
        var type = EncryptedTypeShapes.Encrypted(plain, 5, 11, enclave, 2, 1, 0x10003);
        Assert.Equal(TdsTypeCode.VarBinary, type.Xvt);
        Assert.Equal(0xa5u, type.Dword4);
        Assert.Equal(0x13, type.Flags);
        Assert.Equal(0x31, type.Length);
        Assert.Equal(7, type.CollationWord);
        Assert.Equal(TdsTypeCode.SqlDecimal, type.UnencryptedXvt);
        Assert.Equal((ushort)9, type.EncryptionWord1C);
        Assert.Equal(10, type.EncryptionByte1E);
        Assert.Equal(2, type.EncryptionByte1F);
        Assert.Equal((ushort)5, type.EncryptionWord18);
        Assert.Equal(11ul, type.Qword8);
        Assert.Equal(marker, type.EncryptionByte1A);
        Assert.Equal((ushort)3, type.Word2);
    }

    [Fact]
    public void UnencryptedRebuildsThePlainTypeWithoutTheEncryptedFlag()
    {
        var plain = EncryptedTypeShapes.Unencrypted(EncryptedTypeShapes.Encrypted(new TypeInfo(TdsTypeCode.SqlDecimal, 1, 9, 10, 2, 7), 5, 11, false, 1, 2, 3));
        Assert.Equal(TdsTypeCode.SqlDecimal, plain.Xvt);
        Assert.Equal(0x03, plain.Flags);
        Assert.Equal((ushort)9, plain.Length);
        Assert.Equal(10, plain.Precision);
        Assert.Equal(2, plain.Scale);
        Assert.Equal(7, plain.CollationWord);
        Assert.Equal((uint)TdsTypeCode.SqlDecimal, plain.Dword4);
        Assert.Equal(ulong.MaxValue, plain.Qword8);
        Assert.Equal((ushort)0, plain.Word2);
    }

    [Theory]
    [InlineData(TdsTypeCode.VarBinary, 0x52, 0x12, 0)]
    [InlineData(TdsTypeCode.VarBinary, 0x12, 0x12, 0x21)]
    [InlineData(TdsTypeCode.UserDefined, 0x52, 0x52, 0x21)]
    public void StoringOnAParameterDropsOnlyTheWeakFlag(byte xvt, byte flags, byte expectedFlags, byte expectedMarker)
    {
        var stored = EncryptedTypeShapes.StoredOnParameter(new TypeInfo(xvt, flags, 0, 0, 0, 0) { EncryptionByte1A = 0x21 });
        Assert.Equal(expectedFlags, stored.Flags);
        Assert.Equal(expectedMarker, stored.EncryptionByte1A);
    }
}
