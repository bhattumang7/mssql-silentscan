using SilentScan.Core.Optimizer.Engine.Cardinality;

namespace SilentScan.Tests.Unit;

public sealed class WalkHistogramConstantsTests
{
    private static WalkHistogram Constants(double nullCount, params object[] values) =>
        WalkHistogram.FromConstants(nullCount, values, WalkKeyKind.Numeric, discrete: true);

    [Fact]
    public void ConstantsAreSortedAndCountedPerValue()
    {
        var histogram = Constants(2.0, 3, 1, 3, 2);

        Assert.Equal(1.0, histogram.MinDensity);
        Assert.Equal(1.0, histogram.MinDistinct);
        Assert.Equal([1.0, 2.0], histogram.Steps.Select(step => step.Rows));
        Assert.Equal([1.0, 1.0], histogram.Steps.Select(step => step.Distinct));
        Assert.Equal(2.0, histogram.NullRows);
        Assert.Equal(6.0, histogram.TotalRows);
        Assert.Equal(4.0, histogram.TotalDistinct);
    }

    [Fact]
    public void ASingleRepeatedConstantIsTheMinimum()
    {
        var histogram = Constants(0.0, 5, 5, 5);

        Assert.Equal(3.0, histogram.MinDensity);
        Assert.Empty(histogram.Steps);
        Assert.Equal(3.0, histogram.TotalRows);
    }

    [Fact]
    public void OnlyNullsLeaveNoValues()
    {
        var histogram = Constants(4.0);

        Assert.Equal(4.0, histogram.TotalRows);
        Assert.Equal(0.0, histogram.MinDistinct);
    }

    [Fact]
    public void PointPredicateScalesToOneDistinctValue()
    {
        var histogram = Constants(2.0, 3, 1, 3, 2).PointPredicate();

        Assert.Equal(1.0, histogram.TotalDistinct, 9);
        Assert.Equal(1.5, histogram.TotalRows, 9);
    }

    [Fact]
    public void PointPredicateKeepsASingleValuedHistogram()
    {
        var histogram = Constants(0.0, 5, 5);

        Assert.Same(histogram, histogram.PointPredicate());
    }
}
