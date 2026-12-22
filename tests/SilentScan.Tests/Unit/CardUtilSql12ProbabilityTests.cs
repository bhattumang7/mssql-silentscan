using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine.Cardinality;

namespace SilentScan.Tests.Unit;

public class CardUtilSql12ProbabilityTests
{
    [Theory]
    [InlineData(0.5, 0.5, 0.75)]
    [InlineData(0.0, 0.25, 0.25)]
    [InlineData(1.0, 0.25, 1.0)]
    [InlineData(2.0, 2.0, 2.0)]
    [InlineData(double.NaN, 0.5, 1.0)]
    public void ProbOrTakesTheLargerOfTheMaximumAndTheIndependentUnion(double first, double second, double expected) =>
        Assert.Equal(expected, CardUtilSql12.ProbOr(first, second), 12);

    [Theory]
    [InlineData(0, 0.3f)]
    [InlineData(1, 0.3f)]
    [InlineData(2, 0.1f)]
    [InlineData(3, 0.3f)]
    [InlineData(4, 0.3f)]
    [InlineData(5, 0.9f)]
    [InlineData(6, 0.3f)]
    [InlineData(7, 0.3f)]
    [InlineData(0x25, 0.9f)]
    [InlineData(0x42, 0.1f)]
    [InlineData(0x43, 0.3f)]
    [InlineData(0xc0, 0.1f)]
    public void ProbGuessFromCmpFollowsTheComparisonKind(int kind, float expected) =>
        Assert.Equal((double)expected, CardUtilSql12.ProbGuessFromCmp(kind));

    [Theory]
    [InlineData(100.0, 7.0, 7.0)]
    [InlineData(100.0, 0.25, 1.0)]
    [InlineData(0.5, 0.25, 0.5)]
    [InlineData(0.5, 0.75, 0.75)]
    public void CardDistinctFromHistogramHasAFloorOfOneOrTheCardinality(double cardinality, double distinct, double expected) =>
        Assert.Equal(expected, CardUtilSql12.CardDistinctFromHistogram(cardinality, distinct));

    [Theory]
    [InlineData(0.5, 1, 0.5)]
    [InlineData(1.0, 2, 1.0)]
    [InlineData(16.0, 0, 1.0)]
    [InlineData(16.0, 1, 4.0)]
    [InlineData(16.0, 2, 8.0)]
    public void CardGuessedDistinctCountRaisesTheCardinalityByTheColumnCount(double rows, int columns, double expected) =>
        Assert.Equal(expected, GroupByAndTopCardinalityEstimator.CardGuessedDistinctCount(rows, columns), 12);
}
