using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class DecimalStorageLengthTests
{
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
    [InlineData(40, 0)]
    [InlineData(-1, 0)]
    [InlineData(200, 0)]
    public void OfPrecision_ReturnsTheStorageLengthTheEngineTableHolds(int precision, int expected) =>
        Assert.Equal(expected, DecimalStorageLength.OfPrecision(precision));
}
