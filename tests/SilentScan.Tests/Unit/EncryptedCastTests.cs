using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class EncryptedCastTests
{
    private static int CodePage(int collationWord) => collationWord & 0xff;

    private static TypeInfo Encrypted(byte unencrypted, ushort length = 0, byte precision = 0, byte scale = 0, int collation = 0) =>
        new(TdsTypeCode.VarBinary, 0x12, 0, 0, 0, collation)
        {
            UnencryptedXvt = unencrypted,
            EncryptionWord1C = length,
            EncryptionByte1E = precision,
            EncryptionByte1F = scale,
            EncryptionByte1A = 0x13,
            EncryptionWord18 = 5,
        };

    private static int Run(TypeInfo from, TypeInfo to, bool raise, out EncryptedCastRaise reason) =>
        EncryptedCast.Check(from, to, raise, CodePage, out reason);

    [Fact]
    public void Check_AllowsAnyCastWhenEitherSideIsTheNullType()
    {
        var nullType = new TypeInfo(0x1f, 0, 0, 0, 0, 0);
        Assert.Equal(2, Run(nullType, Encrypted(TdsTypeCode.SqlInt, 4), false, out _));
        Assert.Equal(2, Run(Encrypted(TdsTypeCode.SqlInt, 4), nullType, false, out _));
    }

    [Fact]
    public void Check_AllowsTheCastWhenEitherSideCarriesTheIgnoreFlag()
    {
        var ignoring = new TypeInfo(TdsTypeCode.SqlInt, 0x40, 4, 0, 0, 0);
        Assert.Equal(2, Run(ignoring, Encrypted(TdsTypeCode.SqlInt, 4), false, out _));
        var udt = new TypeInfo(TdsTypeCode.UserDefined, 0x40, 0, 0, 0, 0);
        Assert.Equal(0, Run(udt, Encrypted(TdsTypeCode.SqlInt, 4), false, out _));
    }

    [Theory]
    [InlineData(true, EncryptedCastRaise.EncryptionStateMismatch)]
    [InlineData(false, EncryptedCastRaise.None)]
    public void Check_RefusesOneEncryptedSideAndReportsTheReasonOnlyWhenRaising(bool raise, EncryptedCastRaise expected)
    {
        var plain = new TypeInfo(TdsTypeCode.SqlInt, 0, 4, 0, 0, 0);
        Assert.Equal(0, Run(plain, Encrypted(TdsTypeCode.SqlInt, 4), raise, out var reason));
        Assert.Equal(expected, reason);
    }

    [Fact]
    public void Check_RefusesAClearTextStringOrBinaryOnEitherSide()
    {
        var first = new TypeInfo(TdsTypeCode.VarChar, 0, 8, 0, 0, 0);
        var second = new TypeInfo(TdsTypeCode.VarChar, 0, 8, 0, 0, 0);
        Assert.Equal(0, Run(first, second, false, out _));
    }

    [Theory]
    [InlineData(true, EncryptedCastRaise.EncryptionDetailsMismatch)]
    [InlineData(false, EncryptedCastRaise.None)]
    public void Check_RefusesDifferentEncryptionDetailsAndReportsTheReasonOnlyWhenRaising(bool raise, EncryptedCastRaise expected)
    {
        var first = Encrypted(TdsTypeCode.SqlInt, 4);
        var second = first with { EncryptionWord18 = 6 };
        Assert.Equal(0, Run(first, second, raise, out var reason));
        Assert.Equal(expected, reason);
    }

    [Fact]
    public void Check_ComparesTheLowNibbleAndTheNextThreeBitsOfTheEncryptionByte()
    {
        var first = Encrypted(TdsTypeCode.SqlInt, 4);
        Assert.Equal(0, Run(first, first with { EncryptionByte1A = 0x12 }, false, out _));
        Assert.Equal(0, Run(first, first with { EncryptionByte1A = 0x23 }, false, out _));
        Assert.Equal(2, Run(first, first with { EncryptionByte1A = 0x93 }, false, out _));
    }

    [Fact]
    public void Check_UsesTheMatrixOnTheUnencryptedTypes()
    {
        Assert.Equal(2, Run(Encrypted(TdsTypeCode.SmallInt, 2), Encrypted(TdsTypeCode.SqlInt, 4), false, out _));
        Assert.Equal(0, Run(Encrypted(TdsTypeCode.SqlInt, 4), Encrypted(TdsTypeCode.SmallInt, 2), false, out _));
        Assert.Equal(0, Run(Encrypted(TdsTypeCode.SqlInt, 4), Encrypted(TdsTypeCode.UniqueIdentifier, 16), false, out _));
    }

    [Fact]
    public void Check_AllowsAStringCastOnlyWhenTheTargetLengthIsAtLeastTheSourceLength()
    {
        var narrow = Encrypted(TdsTypeCode.NVarChar, 10, collation: 0x31);
        var wide = Encrypted(TdsTypeCode.NVarChar, 20, collation: 0x31);
        Assert.Equal(2, Run(narrow, wide, false, out _));
        Assert.Equal(0, Run(wide, narrow, false, out _));
    }

    [Fact]
    public void Check_RequiresTheSameCodePageForNonUnicodeStrings()
    {
        var first = Encrypted(TdsTypeCode.VarChar, 10, collation: 0x31);
        Assert.Equal(2, Run(first, Encrypted(TdsTypeCode.VarChar, 10, collation: 0x31), false, out _));
        Assert.Equal(0, Run(first, Encrypted(TdsTypeCode.VarChar, 10, collation: 0x32), false, out _));
        Assert.Equal(0, Run(first, Encrypted(TdsTypeCode.VarChar, 10, collation: -1), false, out _));
    }

    [Fact]
    public void Check_TreatsALargeObjectLengthAsUnlimited()
    {
        var large = Encrypted(TdsTypeCode.VarChar, 0xffff, collation: 0x31);
        var bounded = Encrypted(TdsTypeCode.VarChar, 10, collation: 0x31);
        Assert.Equal(0, Run(large, bounded, false, out _));
        Assert.Equal(2, Run(bounded, large, false, out _));
        Assert.Equal(0xffff, EncryptedCast.MaxDataLengthUnencrypted(Encrypted(TdsTypeCode.Text, 10)));
    }

    [Fact]
    public void Check_RequiresEqualPrecisionAndScaleForNumerics()
    {
        var first = Encrypted(TdsTypeCode.SqlDecimal, 9, 10, 2);
        Assert.Equal(2, Run(first, Encrypted(TdsTypeCode.SqlDecimal, 9, 10, 2), false, out _));
        Assert.Equal(0, Run(first, Encrypted(TdsTypeCode.SqlDecimal, 9, 10, 3), false, out _));
        Assert.Equal(0, Run(first, Encrypted(TdsTypeCode.SqlDecimal, 9, 12, 2), false, out _));
    }

    [Fact]
    public void Check_AllowsATimeCastOnlyWhenTheTargetScaleIsAtLeastTheSourceScale()
    {
        Assert.Equal(2, Run(Encrypted(TdsTypeCode.Time, 5, scale: 3), Encrypted(TdsTypeCode.Time, 5, scale: 7), false, out _));
        Assert.Equal(0, Run(Encrypted(TdsTypeCode.Time, 5, scale: 7), Encrypted(TdsTypeCode.Time, 5, scale: 3), false, out _));
    }

    [Fact]
    public void Check_AllowsOtherMatrixAllowedPairsWithoutFurtherFacetChecks() =>
        Assert.Equal(2, Run(Encrypted(TdsTypeCode.Real, 4), Encrypted(TdsTypeCode.Real, 4), false, out _));

    [Fact]
    public void PrecisionAndScale_AreZeroForUserDefinedAndXmlAndStoredOtherwise()
    {
        Assert.Equal(0, EncryptedCast.PrecisionUnencrypted(Encrypted(TdsTypeCode.UserDefined, 0, 9, 3)));
        Assert.Equal(0, EncryptedCast.ScaleUnencrypted(Encrypted(TdsTypeCode.Xml, 0, 9, 3)));
        Assert.Equal(9, EncryptedCast.PrecisionUnencrypted(Encrypted(TdsTypeCode.SqlDecimal, 0, 9, 3)));
        Assert.Equal(3, EncryptedCast.ScaleUnencrypted(Encrypted(TdsTypeCode.SqlDecimal, 0, 9, 3)));
    }
}
