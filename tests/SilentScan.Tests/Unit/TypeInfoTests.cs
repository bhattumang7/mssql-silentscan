using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class TypeInfoTests
{
    [Theory]
    [InlineData(0xa7, 16)]
    [InlineData(0xaf, 13)]
    [InlineData(0xe7, 17)]
    [InlineData(0xef, 14)]
    [InlineData(0xa5, 15)]
    [InlineData(0xad, 12)]
    [InlineData(0x38, 2)]
    [InlineData(0x34, 1)]
    [InlineData(0x30, 7)]
    [InlineData(0x7f, 8)]
    [InlineData(0x6a, 10)]
    [InlineData(0x2a, 33)]
    [InlineData(0xf0, 27)]
    public void Ordinal_MapsTheTypeByteTheWayTheEngineTableDoes(int xvt, int expected) =>
        Assert.Equal(expected, new TypeInfo((byte)xvt, 0, 0, 0, 0, 0).Ordinal);

    [Theory]
    [InlineData(0xff)]
    [InlineData(0x02)]
    [InlineData(0x03)]
    public void Ordinal_IsNullForAByteTheTableDoesNotMap(int xvt) =>
        Assert.Null(new TypeInfo((byte)xvt, 0, 0, 0, 0, 0).Ordinal);

    [Theory]
    [InlineData(0xa7, 20, true, false)]
    [InlineData(0xa7, 0xffff, false, false)]
    [InlineData(0xe7, 20, false, true)]
    [InlineData(0xe7, 0xffff, false, false)]
    [InlineData(0x38, 4, false, false)]
    public void LimitedStringTests_RequireAStringTypeAndAFiniteLength(int xvt, int length, bool limitedString, bool limitedWideString)
    {
        var type = new TypeInfo((byte)xvt, 0, (ushort)length, 0, 0, 0);
        Assert.Equal(limitedString, type.IsLimitedString);
        Assert.Equal(limitedWideString, type.IsLimitedWideString);
    }

    [Theory]
    [InlineData(0xa7, true)]
    [InlineData(0xaf, true)]
    [InlineData(0xe7, true)]
    [InlineData(0xef, true)]
    [InlineData(0x23, true)]
    [InlineData(0x63, true)]
    [InlineData(0xa5, false)]
    [InlineData(0x38, false)]
    public void IsCharacter_CoversTheSixCharacterTypeBytes(int xvt, bool expected) =>
        Assert.Equal(expected, new TypeInfo((byte)xvt, 0, 0, 0, 0, 0).IsCharacter);

    [Theory]
    [InlineData("Latin1_General_BIN", 0x10008)]
    [InlineData("Latin1_General_BIN2", 0x808)]
    [InlineData("Latin1_General_CI_AS", 0xD008)]
    [InlineData("Latin1_General_CS_AS", 0xC008)]
    [InlineData("SQL_Latin1_General_CP1_CI_AS", 0x3400D008)]
    [InlineData("Latin1_General_100_CI_AS_SC", 0x4D108)]
    [InlineData("latin1_general_ci_as", 0xD008)]
    public void CollationWords_HoldTheWordTheEngineReportsForTheName(string name, int expected)
    {
        Assert.True(CollationWords.TryGet(name, out var word));
        Assert.Equal(expected, word);
    }

    [Fact]
    public void CollationWords_CoverEveryCollationTheEngineListed() => Assert.Equal(5540, CollationWords.Count);

    [Fact]
    public void CollationWords_ReturnNothingForAnUnknownName() => Assert.False(CollationWords.TryGet("No_Such_Collation", out _));
}
