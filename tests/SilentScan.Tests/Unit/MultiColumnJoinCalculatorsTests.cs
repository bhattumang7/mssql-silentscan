using SilentScan.Core.Optimizer.Engine.Cardinality;

namespace SilentScan.Tests.Unit;

public class MultiColumnJoinCalculatorsTests
{
    [Fact]
    public void SelectivityIsOneOverTheLargerDistinctCount()
    {
        var selectivity = MultiColumnJoinCalculators.EqualsSelectivity(12.0, 107.21729, [1.0 / 12.0, 0.1]);

        Assert.Equal(1.0 / 107.21729, selectivity, 12);
    }

    [Fact]
    public void SelectivityDoesNotExceedAnyConjunct()
    {
        var selectivity = MultiColumnJoinCalculators.EqualsSelectivity(2.0, 4.0, [0.5, 0.125]);

        Assert.Equal(0.125, selectivity, 12);
    }

    [Fact]
    public void SelectivityIsZeroWithoutADistinctCount()
    {
        Assert.Equal(0.0, MultiColumnJoinCalculators.EqualsSelectivity(0.0, 0.0, [0.5]));
    }
}
