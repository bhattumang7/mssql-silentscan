using SilentScan.Core.Optimizer.Engine.Cardinality;

namespace SilentScan.Tests.Unit;

public class GroupedHistogramTests
{
    private static WalkHistogram Histogram(double minDensity, double stepRows, double stepDistinct) => new(
        new WalkKey(1.0, 0),
        minDensity,
        1.0,
        1.0,
        [new WalkStep(new WalkKey(20.0, 0), stepRows, stepDistinct, stepDistinct)],
        0.0,
        0.0,
        0.0,
        WalkKeyKind.Numeric);

    [Fact]
    public void GroupingLeavesOneRowPerDistinctValue()
    {
        var grouped = Histogram(8.0, 72.0, 9.0).Grouped(80.0, 10.0);

        Assert.Equal(1.0, grouped.MinDensity, 9);
        Assert.Equal(9.0, grouped.Steps[0].Rows, 9);
        Assert.Equal(10.0, grouped.TotalRows, 9);
    }

    [Fact]
    public void GroupingTrimsOnlyTheRepeatedValues()
    {
        var grouped = Histogram(70.0, 10.0, 10.0).Grouped(80.0, 11.0);

        Assert.Equal(1.0, grouped.MinDensity, 9);
        Assert.Equal(10.0, grouped.Steps[0].Rows, 9);
        Assert.Equal(11.0, grouped.TotalRows, 9);
    }
}
