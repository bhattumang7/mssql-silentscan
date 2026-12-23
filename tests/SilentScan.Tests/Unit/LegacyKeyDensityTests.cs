using SilentScan.Core.Optimizer.Engine.Cardinality;

namespace SilentScan.Tests.Unit;

public sealed class LegacyKeyDensityTests
{
    [Theory]
    [InlineData(100.0, 101, false)]
    [InlineData(101.0, 101, true)]
    [InlineData(5000.0, 200, true)]
    [InlineData(199.9, 200, true)]
    [InlineData(199.0, 200, false)]
    public void HistogramIsRobustWhenRowsReachTheStepCount(double rows, int steps, bool expected) =>
        Assert.Equal(expected, LegacyKeyDensity.IsRobust(rows, steps));

    [Theory]
    [InlineData(5000.0, 100.0, 10.0, 1.001, 1000.0)]
    [InlineData(1995.0, 20.02997, 10.0, 1.001, 200.2997)]
    [InlineData(5000.0, 1001.0, 10.0, 1.001, 5005.0)]
    public void InnerRowsAreTheSmallerOfTheTwoContainmentProducts(double leftRows, double rightRows, double leftPerValue, double rightPerValue, double expected)
    {
        var selectivity = LegacyKeyDensity.InnerSelectivity(leftRows, rightRows, leftPerValue, rightPerValue);

        Assert.Equal(expected, selectivity * leftRows * rightRows, 3);
    }
}
