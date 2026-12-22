using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class EncryptionSupportTests
{
    private static TypeInfo Of(byte xvt, uint typeId = 0) => new TypeInfo(xvt, 0, 8, 0, 0, 0) with { Dword4 = typeId == 0 ? xvt : typeId };

    [Theory]
    [InlineData(TdsTypeCode.SqlInt)]
    [InlineData(TdsTypeCode.VarChar)]
    [InlineData(TdsTypeCode.NVarChar)]
    [InlineData(TdsTypeCode.UniqueIdentifier)]
    [InlineData(TdsTypeCode.DateTime2)]
    [InlineData(TdsTypeCode.SqlDecimal)]
    [InlineData(TdsTypeCode.Bit)]
    public void BuiltInScalarTypesAreSupported(byte xvt) => Assert.True(EncryptionSupport.IsSupported(Of(xvt)));

    [Theory]
    [InlineData(TdsTypeCode.Text)]
    [InlineData(TdsTypeCode.NText)]
    [InlineData(TdsTypeCode.Image)]
    [InlineData(TdsTypeCode.SqlVariant)]
    [InlineData(TdsTypeCode.Xml)]
    [InlineData(TdsTypeCode.UserDefined)]
    [InlineData(TdsTypeCode.Table)]
    [InlineData(0xbd)]
    public void LargeObjectXmlClrTableAndTimestampTypesAreNot(byte xvt) => Assert.False(EncryptionSupport.IsSupported(Of(xvt)));

    [Fact]
    public void AliasTypesAndMaxBinaryAreNotSupported()
    {
        Assert.False(EncryptionSupport.IsSupported(Of(TdsTypeCode.VarChar, 257)));
        Assert.False(EncryptionSupport.IsSupported(Of(TdsTypeCode.VarBinary, 0xff)));
        Assert.True(EncryptionSupport.IsSupported(Of(TdsTypeCode.VarBinary)));
    }

    [Fact]
    public void ADeclaredVariableIsFlaggedRandomizedUnlessAMapTableVariableOrUnsupportedType()
    {
        var flagged = EncryptionSupport.ForDeclaredVariable(Of(TdsTypeCode.VarChar), false, false);
        Assert.NotEqual(0, flagged.Flags & 0x40);
        Assert.Equal(0x20, flagged.EncryptionByte1A);
        Assert.Equal(0, EncryptionSupport.ForDeclaredVariable(Of(TdsTypeCode.VarChar), true, false).Flags & 0x40);
        Assert.Equal(0, EncryptionSupport.ForDeclaredVariable(Of(TdsTypeCode.VarChar), false, true).Flags & 0x40);
        Assert.Equal(0, EncryptionSupport.ForDeclaredVariable(Of(TdsTypeCode.Text), false, false).Flags & 0x40);
    }

    [Fact]
    public void TheDescriptorOfAFlaggedVariableIsFlaggedRandomizedAndOtherwisePlaintext()
    {
        var descriptor = EncryptionSupport.DescriptorOfVariable(EncryptionSupport.ForDeclaredVariable(Of(TdsTypeCode.VarChar), false, false));
        Assert.True(descriptor.IsFlagged);
        Assert.Equal(EncryptionMetadata.RandomizedKind, descriptor.Kind);
        Assert.Equal(EncryptionMetadata.Plaintext, EncryptionSupport.DescriptorOfVariable(Of(TdsTypeCode.Text)));
    }

    [Fact]
    public void ComparingAnEncryptedColumnWithAnUnsupportedTypeVariableFailsEvenForEquality()
    {
        var column = new EncryptionMetadata(7, 3, 0x1234, EncryptionMetadata.DeterministicKind, 2, 1, 0, EncryptionMetadata.DeterministicKind);
        var variable = EncryptionSupport.DescriptorOfVariable(Of(TdsTypeCode.Text));
        Assert.Equal(33277, EncryptionDeduction.CompareOperands(column, variable, EncryptionDeduction.ForCompare(EncryptionDeduction.Equal, false, false, true, false)));
    }
}
