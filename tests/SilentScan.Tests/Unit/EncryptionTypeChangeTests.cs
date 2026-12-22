using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class EncryptionTypeChangeTests
{
    private static int CodePage(int word) => word & 0xff;

    private static TypeInfo Plain(byte xvt, ushort length = 4, int collation = 0) => new(xvt, 0, length, 0, 0, collation);

    private static TypeInfo Encrypted(byte underlying, byte state, ushort length = 4, int collation = 0, byte precision = 0, byte scale = 0) =>
        new(TdsTypeCode.VarBinary, 0x12, 0, 0, 0, collation)
        {
            UnencryptedXvt = underlying,
            EncryptionWord1C = length,
            EncryptionByte1A = state,
            EncryptionByte1E = precision,
            EncryptionByte1F = scale,
        };

    [Theory]
    [InlineData(TdsTypeCode.SqlChar, true)]
    [InlineData(TdsTypeCode.VarChar, true)]
    [InlineData(TdsTypeCode.Text, true)]
    [InlineData(TdsTypeCode.NVarChar, false)]
    [InlineData(TdsTypeCode.NChar, false)]
    [InlineData(TdsTypeCode.NText, false)]
    [InlineData(TdsTypeCode.VarBinary, false)]
    public void IsNonUnicodeOrEncryptedNonUnicode_ReadsThePlainAndTheUnderlyingType(byte underlying, bool expected)
    {
        Assert.Equal(expected, EncryptionTypeChange.IsNonUnicodeOrEncryptedNonUnicode(Plain(underlying)));
        Assert.Equal(expected, EncryptionTypeChange.IsNonUnicodeOrEncryptedNonUnicode(Encrypted(underlying, 0)));
    }

    [Fact]
    public void IsNonUnicodeOrEncryptedNonUnicode_IgnoresTheUnderlyingTypeOfAUserDefinedType() =>
        Assert.False(EncryptionTypeChange.IsNonUnicodeOrEncryptedNonUnicode(
            new TypeInfo(TdsTypeCode.UserDefined, 0x10, 0, 0, 0, 0) { UnencryptedXvt = TdsTypeCode.VarChar }));

    [Fact]
    public void Check_IsFalseWhenNeitherSideIsEncrypted() =>
        Assert.False(EncryptionTypeChange.Check(Plain(TdsTypeCode.SqlInt), Plain(TdsTypeCode.SqlInt), CodePage, out _));

    [Fact]
    public void Check_AcceptsAnEncryptedSourceWhenTheEnclaveBitIsSet()
    {
        var source = Encrypted(TdsTypeCode.SqlInt, 0x80);
        Assert.True(EncryptionTypeChange.Check(source, Plain(TdsTypeCode.SqlInt), CodePage, out var reason));
        Assert.Equal(EncryptionChangeReason.None, reason);
    }

    [Fact]
    public void Check_ReportsTheMissingEnclaveBit()
    {
        var source = Encrypted(TdsTypeCode.SqlInt, 0x00);
        Assert.False(EncryptionTypeChange.Check(source, Plain(TdsTypeCode.SqlInt), CodePage, out var reason));
        Assert.Equal(EncryptionChangeReason.EnclaveNotAllowed, reason);
    }

    [Fact]
    public void Check_ReportsDifferentUnderlyingTypes()
    {
        var source = Encrypted(TdsTypeCode.SqlInt, 0x80);
        Assert.False(EncryptionTypeChange.Check(source, Plain(TdsTypeCode.SmallInt, 2), CodePage, out var reason));
        Assert.Equal(EncryptionChangeReason.UnderlyingTypesDiffer, reason);
    }

    [Fact]
    public void Check_AsksForABinaryCollationWhenTheEncryptedTargetIsCharacter()
    {
        var latin = 0x0409;
        var target = Encrypted(TdsTypeCode.VarChar, 0x80, 20, latin);
        Assert.False(EncryptionTypeChange.Check(Plain(TdsTypeCode.VarChar, 20, latin), target, CodePage, out var reason));
        Assert.Equal(EncryptionChangeReason.CollationNotBinary, reason);
    }

    [Fact]
    public void Check_AcceptsAnEncryptedTargetWhenItsEncryptionKindIsTwo()
    {
        var target = Encrypted(TdsTypeCode.VarChar, 0xa0, 20, 0x0409);
        Assert.True(EncryptionTypeChange.Check(Plain(TdsTypeCode.VarChar, 20, 0x0409), target, CodePage, out _));
    }

    [Fact]
    public void Check_IsFalseForTwoEncryptedTypesWithDifferentLowStateNibbles()
    {
        var first = Encrypted(TdsTypeCode.SqlInt, 0x81);
        var second = Encrypted(TdsTypeCode.SqlInt, 0x82);
        Assert.False(EncryptionTypeChange.Check(first, second, CodePage, out var reason));
        Assert.Equal(EncryptionChangeReason.None, reason);
    }

    [Fact]
    public void Check_IsFalseForTwoIdenticallyEncryptedTypes()
    {
        var first = Encrypted(TdsTypeCode.SqlInt, 0x80);
        Assert.False(EncryptionTypeChange.Check(first, first, CodePage, out var reason));
        Assert.Equal(EncryptionChangeReason.None, reason);
    }

    [Fact]
    public void Check_AcceptsTwoEncryptedTypesWithDifferentKindsWhenBothAllowTheChange()
    {
        var first = Encrypted(TdsTypeCode.SqlInt, 0x80);
        var second = Encrypted(TdsTypeCode.SqlInt, 0x90);
        Assert.True(EncryptionTypeChange.Check(first, second, CodePage, out _));
    }

    [Fact]
    public void IsEqualUptoCodePage_IgnoresTheCodePageButNotTheLength()
    {
        var a = Plain(TdsTypeCode.VarChar, 20, 0x0409);
        Assert.True(EncryptionTypeChange.IsEqualUptoCodePage(a, a with { CollationWord = 0x0809 }, false, false, false, CodePage));
        Assert.False(EncryptionTypeChange.IsEqualUptoCodePage(a, a with { CollationWord = 0x0405 }, false, false, false, CodePage));
        Assert.False(EncryptionTypeChange.IsEqualUptoCodePage(a, a with { Length = 21 }, false, false, false, CodePage));
    }

    [Fact]
    public void IsEqualUptoCodePage_ComparesPrecisionAndScaleForFixedPoint()
    {
        var a = new TypeInfo(TdsTypeCode.SqlDecimal, 0, 9, 10, 2, 0);
        Assert.True(EncryptionTypeChange.IsEqualUptoCodePage(a, a, false, false, false, CodePage));
        Assert.False(EncryptionTypeChange.IsEqualUptoCodePage(a, a with { Scale = 3 }, false, false, false, CodePage));
    }

    [Fact]
    public void Unencrypted_ClearsTheFlagAndTakesTheUnderlyingFields()
    {
        var plain = EncryptionTypeChange.Unencrypted(Encrypted(TdsTypeCode.SqlDecimal, 0x80, 9, 0x0409, 12, 3));
        Assert.Equal(TdsTypeCode.SqlDecimal, plain.Xvt);
        Assert.Equal(0x02, plain.Flags);
        Assert.Equal(12, plain.Precision);
        Assert.Equal(3, plain.Scale);
        Assert.Equal(0x0409, plain.CollationWord);
    }
}
