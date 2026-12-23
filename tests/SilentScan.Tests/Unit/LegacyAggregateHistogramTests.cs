using SilentScan.Core.Optimizer.Engine.Cardinality;

namespace SilentScan.Tests.Unit;

public sealed class LegacyAggregateHistogramTests
{
    [Theory]
    [InlineData(0.0, 2.0, 1.0, 8.0, 4.0)]
    [InlineData(6.0, 2.0, 2.0, 8.0, 4.0)]
    public void GroupCountIsTheDistinctShareOfTheHistogramTimesTheRows(
        double rangeRows, double equalRows, double averageRangeRows, double rows, double expected)
    {
        var steps = rangeRows == 0.0
            ? Enumerable.Range(0, 4).Select(value => new LegacyAggregateStep(value, 0.0, equalRows, averageRangeRows)).ToList()
            : [new LegacyAggregateStep(3.0, rangeRows, equalRows, averageRangeRows)];
        var histogram = LegacyHistogramWalk.FromAggregate(0.0, steps, true);

        Assert.Equal(expected, LegacyAggregateHistogram.DistinctCount(histogram, rows), 9);
    }
}
