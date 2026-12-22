using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class TypeInfoConstructionTests
{
    [Theory]
    [InlineData(TdsTypeCode.Image, 0x10, 0, 0)]
    [InlineData(TdsTypeCode.Text, 0x10, 0, 0)]
    [InlineData(TdsTypeCode.UniqueIdentifier, 0x10, 0, 0)]
    [InlineData(TdsTypeCode.Date, 3, 10, 0)]
    [InlineData(TdsTypeCode.Time, 5, 16, 7)]
    [InlineData(TdsTypeCode.DateTime2, 8, 27, 7)]
    [InlineData(TdsTypeCode.DateTimeOffset, 10, 34, 7)]
    [InlineData(TdsTypeCode.TinyInt, 1, 3, 0)]
    [InlineData(TdsTypeCode.SmallInt, 2, 5, 0)]
    [InlineData(TdsTypeCode.SqlInt, 4, 10, 0)]
    [InlineData(TdsTypeCode.SmallDateTime, 4, 16, 0)]
    [InlineData(TdsTypeCode.Real, 4, 24, 0)]
    [InlineData(TdsTypeCode.Money, 8, 19, 4)]
    [InlineData(TdsTypeCode.DateTime, 8, 23, 3)]
    [InlineData(TdsTypeCode.SqlFloat, 8, 53, 0)]
    [InlineData(TdsTypeCode.SqlVariant, 0x1f50, 0, 0)]
    [InlineData(TdsTypeCode.NText, 0x10, 0, 0)]
    [InlineData(TdsTypeCode.Bit, 1, 1, 0)]
    [InlineData(TdsTypeCode.SqlDecimal, 9, 18, 0)]
    [InlineData(TdsTypeCode.Numeric, 9, 18, 0)]
    [InlineData(TdsTypeCode.SmallMoney, 4, 10, 4)]
    [InlineData(TdsTypeCode.BigInt, 8, 19, 0)]
    [InlineData(TdsTypeCode.VarBinary, 1, 0, 0)]
    [InlineData(TdsTypeCode.VarChar, 1, 0, 0)]
    [InlineData(TdsTypeCode.Binary, 1, 0, 0)]
    [InlineData(TdsTypeCode.SqlChar, 1, 0, 0)]
    [InlineData(TdsTypeCode.Timestamp, 8, 0, 0)]
    [InlineData(TdsTypeCode.NVarChar, 2, 0, 0)]
    [InlineData(TdsTypeCode.NChar, 2, 0, 0)]
    [InlineData(TdsTypeCode.Table, 8, 0, 0)]
    public void InitTakesTheDefaultLengthPrecisionAndScale(byte xvt, int length, int precision, int scale)
    {
        var type = TypeInfoConstruction.Init(xvt);
        Assert.Equal((length, precision, scale), (type.Length, type.Precision, type.Scale));
        Assert.Equal(xvt, type.Dword4);
        Assert.Equal(ulong.MaxValue, type.Qword8);
        Assert.Equal(0, type.Flags);
    }

    [Theory]
    [InlineData(TdsTypeCode.UserDefined)]
    [InlineData(TdsTypeCode.Xml)]
    public void InitLeavesTheDefaultsOutForUserDefinedAndXml(byte xvt)
    {
        var type = TypeInfoConstruction.Init(xvt);
        Assert.Equal((0, 0, 0), (type.Length, type.Precision, type.Scale));
    }

    [Fact]
    public void ANotNullConstructionSetsTheFirstFlagBit()
    {
        Assert.Equal(0, TypeInfoConstruction.Create(TdsTypeCode.SqlInt, true).Flags);
        Assert.Equal(1, TypeInfoConstruction.Create(TdsTypeCode.SqlInt, false).Flags);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 5)]
    [InlineData(9, 5)]
    [InlineData(10, 9)]
    [InlineData(19, 9)]
    [InlineData(20, 13)]
    [InlineData(28, 13)]
    [InlineData(29, 17)]
    [InlineData(38, 17)]
    [InlineData(39, 0)]
    public void PrecisionDecidesTheLengthOfANumericType(byte precision, int expectedLength)
    {
        var type = TypeInfoConstruction.CreateWithPrecision(TdsTypeCode.SqlDecimal, true, precision, 2);
        Assert.Equal(expectedLength, type.Length);
        Assert.Equal((precision, (byte)2), (type.Precision, type.Scale));
    }

    [Theory]
    [InlineData(TdsTypeCode.Time, 0, 3, 8)]
    [InlineData(TdsTypeCode.Time, 7, 5, 16)]
    [InlineData(TdsTypeCode.DateTime2, 0, 6, 19)]
    [InlineData(TdsTypeCode.DateTime2, 3, 7, 23)]
    [InlineData(TdsTypeCode.DateTimeOffset, 0, 8, 26)]
    [InlineData(TdsTypeCode.DateTimeOffset, 7, 10, 34)]
    public void TimeScaleDecidesLengthAndPrecision(byte xvt, byte scale, int length, int precision)
    {
        var type = TypeInfoConstruction.CreateWithTimeScale(xvt, true, scale);
        Assert.Equal((length, precision, (int)scale), (type.Length, type.Precision, type.Scale));
    }

    [Fact]
    public void ACollationIsStoredOnlyForCharacterTypes()
    {
        Assert.Equal(0x1008, TypeInfoConstruction.CreateWithCollation(TdsTypeCode.VarChar, true, 0x1008).CollationWord);
        Assert.Equal(0, TypeInfoConstruction.CreateWithCollation(TdsTypeCode.SqlInt, true, 0x1008).CollationWord);
    }

    [Fact]
    public void InputsBeyondTheTablesAreRefusedInsteadOfGuessed()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => TypeInfoConstruction.CreateWithPrecision(TdsTypeCode.SqlDecimal, true, 41, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => TypeInfoConstruction.CreateWithTimeScale(TdsTypeCode.Time, true, 8));
        Assert.Throws<ArgumentOutOfRangeException>(() => TypeInfoConstruction.CreateWithTimeScale(TdsTypeCode.SqlInt, true, 0));
    }
}
