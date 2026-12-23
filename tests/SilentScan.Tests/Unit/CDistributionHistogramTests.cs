using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine.Cardinality;

namespace SilentScan.Tests.Unit;

public sealed class CDistributionHistogramTests
{
    private static WalkStep Step(int key, double rows, double distinct) => new(new WalkKey(key, 0), rows, distinct, distinct);

    private static WalkHistogram Histogram(double minDensity, double minDistinct, params WalkStep[] steps) =>
        new(new WalkKey(10, 0), minDensity, minDistinct, minDistinct, steps, 0.0, 0.0, 0.0, WalkKeyKind.Numeric);

    private static WalkHistogram Sample() => Histogram(2.0, 1.0, Step(19, 9.0, 9.0), Step(20, 3.0, 1.0));

    private static double FilteredRows(WalkHistogram histogram, int code, int compatibilityLevel)
    {
        Assert.True(EngineHistogramIntervalFilter.TryFilter(histogram, [new IntervalElement(10, code)], false, compatibilityLevel, out var result));
        Assert.NotNull(result);
        return result.TotalRows;
    }

    [Theory]
    [InlineData(EngineHistogramIntervalFilter.Equal, 150, 2.0)]
    [InlineData(EngineHistogramIntervalFilter.Equal, 170, 2.0)]
    [InlineData(EngineHistogramIntervalFilter.LessThanOrEqual, 150, 2.0)]
    [InlineData(EngineHistogramIntervalFilter.LessThanOrEqual, 170, 2.0)]
    [InlineData(EngineHistogramIntervalFilter.LessThan, 150, 0.0)]
    [InlineData(EngineHistogramIntervalFilter.GreaterThan, 150, 12.0)]
    [InlineData(EngineHistogramIntervalFilter.GreaterThan, 170, 12.0)]
    [InlineData(EngineHistogramIntervalFilter.GreaterThanOrEqual, 150, 14.0)]
    public void BoundaryAtTheMinimumIsTranslated(int code, int compatibilityLevel, double expectedRows)
    {
        Assert.Equal(expectedRows, FilteredRows(Sample(), code, compatibilityLevel), 9);
    }

    [Theory]
    [InlineData(EngineHistogramIntervalFilter.Equal, 150, 2.0)]
    [InlineData(EngineHistogramIntervalFilter.Equal, 170, 2.0)]
    [InlineData(EngineHistogramIntervalFilter.LessThanOrEqual, 150, 2.0)]
    [InlineData(EngineHistogramIntervalFilter.GreaterThan, 150, 0.0)]
    [InlineData(EngineHistogramIntervalFilter.GreaterThanOrEqual, 170, 2.0)]
    public void HistogramWithOnlyAMinimumIsFiltered(int code, int compatibilityLevel, double expectedRows)
    {
        Assert.Equal(expectedRows, FilteredRows(Histogram(2.0, 1.0), code, compatibilityLevel), 9);
    }

    [Fact]
    public void OverlapWithoutAMinimumIsOneForThisSideAndZeroForTheOther()
    {
        var empty = Histogram(0.0, 0.0);

        Assert.True(EngineHistogramIntervalFilter.TryOverlapSelectivity(empty, Sample(), 150, out var fromEmpty));
        Assert.Equal(1.0, fromEmpty);
        Assert.True(EngineHistogramIntervalFilter.TryOverlapSelectivity(Sample(), empty, 150, out var againstEmpty));
        Assert.Equal(0.0, againstEmpty);
    }

    [Theory]
    [InlineData(10, 5, 150, 12.0)]
    [InlineData(10, 7, 150, 14.0)]
    [InlineData(15, 0, 150, 0.0)]
    public void CombinedComparisonCodesAreTranslated(int value, int code, int compatibilityLevel, double expectedRows)
    {
        Assert.True(EngineHistogramIntervalFilter.TryFilter(Sample(), [new IntervalElement(value, code)], false, compatibilityLevel, out var result));
        Assert.NotNull(result);
        Assert.Equal(expectedRows, result.TotalRows, 9);
    }

    [Fact]
    public void HistogramWithOnlyNullsKeepsNoRowsForAComparison()
    {
        var nulls = new WalkHistogram(new WalkKey(10, 0), 0.0, 0.0, 0.0, [], 5.0, 1.0, 1.0, WalkKeyKind.Numeric);

        Assert.Equal(0.0, FilteredRows(nulls, EngineHistogramIntervalFilter.Equal, 150), 9);
    }

    [Theory]
    [InlineData((int)HistogramJoinKind.Semi, 0.0)]
    [InlineData((int)HistogramJoinKind.Anti, 1.0)]
    public void JoinToAHistogramWithoutAMinimumKeepsOnlyThePreservedRows(int kind, double expected)
    {
        var selectivity = EngineHistogramJoinWalk.EstimateSelectivity(Sample(), Histogram(0.0, 0.0), EngineHistogramIntervalFilter.Equal, (HistogramJoinKind)kind);

        Assert.Equal(expected, selectivity);
    }

    [Theory]
    [InlineData((int)HistogramWalkerKind.Linear)]
    [InlineData((int)HistogramWalkerKind.ContainmentBased)]
    public void StepByStepWalkersMatchEveryStepOfAnIdenticalHistogram(int walker)
    {
        var selectivity = EngineHistogramJoinWalk.EstimateSelectivity(
            Sample(),
            Sample(),
            EngineHistogramIntervalFilter.Equal,
            HistogramJoinKind.Inner,
            walker: (HistogramWalkerKind)walker);

        Assert.NotNull(selectivity);
        Assert.Equal(22.0 / 196.0, selectivity.Value, 9);
    }

    [Theory]
    [InlineData((int)HistogramWalkerKind.Coarse, 18.4)]
    [InlineData((int)HistogramWalkerKind.Linear, 22.0)]
    [InlineData((int)HistogramWalkerKind.ContainmentBased, 22.0)]
    public void JoinOutputHistogramHoldsTheJoinedRows(int walker, double rows)
    {
        var output = EngineHistogramJoinWalk.JoinOutput(Sample(), Sample(), EngineHistogramIntervalFilter.Equal, false, (HistogramWalkerKind)walker);

        Assert.NotNull(output);
        Assert.Equal(rows, output.TotalRows, 9);
    }

    [Fact]
    public void AccumulatedTotalsStayFinite()
    {
        var histogram = Histogram(1.0, 1.0, Step(19, double.MaxValue, 1.0), Step(20, double.MaxValue, 1.0));

        Assert.Equal(double.MaxValue, histogram.TotalRows);
    }

    [Theory]
    [InlineData(11.0, 10.0, 10.0, true)]
    [InlineData(12.0, 10.0, 10.0, false)]
    [InlineData(5.0, 10.0, 9.0, false)]
    [InlineData(0.0, 0.0, 0.0, true)]
    [InlineData(double.NaN, 10.0, 10.0, false)]
    [InlineData(5.0, double.NaN, double.NaN, false)]
    public void AssumeUniqueNeedsEqualDistinctCountsAndTenPercentHeadroom(double rows, double distinct, double upper, bool expected)
    {
        Assert.Equal(expected, WalkHistogram.AssumeUnique(rows, distinct, upper));
    }

    [Fact]
    public void MungedDistinctCountAtFullProbabilityIsTheTotal()
    {
        Assert.Equal(11.0, Sample().CardDistinctMunged(1.0), 9);
    }

    [Fact]
    public void MungedDistinctCountAddsTheSampledValueOfEveryStep()
    {
        var histogram = Histogram(1.0, 1.0, Step(20, 4.0, 4.0));

        Assert.Equal(2.5, histogram.CardDistinctMunged(0.5), 9);
    }

    [Fact]
    public void MungedDistinctCountFallsBackToTheAverageDensity()
    {
        var histogram = Histogram(0.0, 3.0, Step(20, 6.0, 0.0));
        var expected = 3.0 * GroupByAndTopCardinalityEstimator.ProbSampleWithoutReplacement(6.0, 2.0, 3.0);

        Assert.True(expected > 0.0);
        Assert.Equal(expected, histogram.CardDistinctMunged(0.5), 9);
    }
}
