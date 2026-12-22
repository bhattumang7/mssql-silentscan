using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class HeldStringLengthTests
{
    private static TypeInfo Of(byte xvt, ushort length = 0) => new(xvt, 0, length, 0, 0, 0);

    private static int LengthFor(byte destination, byte source, ushort sourceLength = 0) =>
        HeldStringLength.Fit(Of(destination), Of(source, sourceLength)).Length;

    [Theory]
    [InlineData(TdsTypeCode.TinyInt, 4)]
    [InlineData(TdsTypeCode.SmallInt, 6)]
    [InlineData(TdsTypeCode.SqlInt, 12)]
    [InlineData(TdsTypeCode.BigInt, 24)]
    [InlineData(TdsTypeCode.Real, 23)]
    [InlineData(TdsTypeCode.SqlFloat, 23)]
    [InlineData(TdsTypeCode.SqlDecimal, 41)]
    [InlineData(TdsTypeCode.Numeric, 41)]
    [InlineData(TdsTypeCode.Bit, 1)]
    [InlineData(TdsTypeCode.Money, 40)]
    public void NumberSourcesNeedTheirTextWidth(byte source, int expected)
    {
        Assert.Equal(expected, LengthFor(TdsTypeCode.VarChar, source));
        Assert.Equal(expected * 2, LengthFor(TdsTypeCode.NVarChar, source));
    }

    [Fact]
    public void StringSourcesDoubleOnlyForAUnicodeDestination()
    {
        Assert.Equal(30, LengthFor(TdsTypeCode.VarChar, TdsTypeCode.VarChar, 30));
        Assert.Equal(60, LengthFor(TdsTypeCode.NVarChar, TdsTypeCode.VarChar, 30));
    }

    [Fact]
    public void BinaryAndWideSourcesKeepTheirLength()
    {
        Assert.Equal(30, LengthFor(TdsTypeCode.NVarChar, TdsTypeCode.VarBinary, 30));
        Assert.Equal(30, LengthFor(TdsTypeCode.NVarChar, TdsTypeCode.NChar, 30));
    }

    [Fact]
    public void LegacyLargeObjectSourcesGetTheCap()
    {
        Assert.Equal(8000, LengthFor(TdsTypeCode.VarChar, TdsTypeCode.Text));
        Assert.Equal(8000, LengthFor(TdsTypeCode.NVarChar, TdsTypeCode.Image));
    }

    [Fact]
    public void UnlimitedSourceMakesTheDestinationUnlimited()
    {
        var result = HeldStringLength.Fit(Of(TdsTypeCode.SqlChar), Of(TdsTypeCode.NVarChar, TypeInfo.UnlimitedLength));
        Assert.Equal(TdsTypeCode.VarChar, result.Xvt);
        Assert.Equal(TypeInfo.UnlimitedLength, result.Length);
    }

    [Fact]
    public void ZeroLengthBecomesOneOrTwoForVariableDestinations()
    {
        Assert.Equal(1, LengthFor(TdsTypeCode.VarChar, 0));
        Assert.Equal(2, LengthFor(TdsTypeCode.NVarChar, 0));
        Assert.Equal(0, LengthFor(TdsTypeCode.Text, 0));
    }

    [Fact]
    public void LongWideSourceIsCapped()
    {
        Assert.Equal(8000, LengthFor(TdsTypeCode.NVarChar, TdsTypeCode.VarChar, 7000));
    }

    [Theory]
    [InlineData(0x02)]
    [InlineData(0x31)]
    [InlineData(0x90)]
    public void SourceWithoutATypeClassGetsTheCap(byte source)
    {
        Assert.Equal(8000, LengthFor(TdsTypeCode.VarChar, source));
        Assert.Equal(8000, LengthFor(TdsTypeCode.NVarChar, source));
    }

    [Theory]
    [InlineData(TdsTypeCode.Image, 0, 8100)]
    [InlineData(TdsTypeCode.Text, 16, 8100)]
    [InlineData(TdsTypeCode.NText, 16, 8100)]
    [InlineData(TdsTypeCode.Xml, 16, 8100)]
    [InlineData(TdsTypeCode.Json, 16, 8100)]
    [InlineData(TdsTypeCode.VarChar, 0xffff, 8100)]
    [InlineData(TdsTypeCode.VarChar, 30, 30)]
    public void MaximumLengthIsTheLargeObjectLengthForUnlimitedAndLargeObjectTypes(byte xvt, ushort length, int expected) =>
        Assert.Equal(expected, SafeConversion.MaxLength(Of(xvt, length)));
}
