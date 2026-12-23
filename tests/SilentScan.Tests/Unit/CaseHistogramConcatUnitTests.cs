using SilentScan.Core.Optimizer.Engine.Cardinality;

namespace SilentScan.Tests.Unit;

public sealed class CaseHistogramConcatUnitTests
{
    [Fact]
    public void DistinctCountIsHalfOfTheSumAndTheLargestBranch()
    {
        Assert.Equal(125.0, EngineHistogramConcat.DistinctUnionAll([1.0, 1.0], [100.0, 50.0]), 9);
        Assert.Equal(0.0, EngineHistogramConcat.DistinctUnionAll([0.0, 0.0], [100.0, 50.0]), 9);
    }

    [Fact]
    public void ValueStatisticsCombineByProbabilityOfExistence()
    {
        var (density, distinct, upper) = EngineHistogramConcat.ValueStats([(10.0, 0.5, 0.5), (20.0, 0.5, 0.5)], 1.0);

        Assert.Equal(20.0, density, 9);
        Assert.Equal(0.75, distinct, 9);
        Assert.Equal(0.75, upper, 9);
    }

    [Fact]
    public void ConstantBranchSplitsTheStepItFallsIn()
    {
        var column = new WalkHistogram(new WalkKey(0, 0), 10.0, 1.0, 1.0, [new WalkStep(new WalkKey(10, 0), 100.0, 10.0, 10.0)], 0.0, 0.0, 0.0, WalkKeyKind.Numeric);
        var constant = new WalkHistogram(new WalkKey(5, 0), 700.0, 1.0, 1.0, [], 0.0, 0.0, 0.0, WalkKeyKind.Numeric);

        var result = EngineHistogramConcat.Concat([new ConcatInput(column, 1.0), new ConcatInput(constant, 1.0)], 1.0, 170);

        Assert.NotNull(result);
        Assert.Equal(10.0, result.MinDensity, 9);
        Assert.Equal(2, result.Steps.Length);
        Assert.Equal(750.0, result.Steps[0].Rows, 9);
        Assert.Equal(5.0, result.Steps[0].Distinct, 9);
        Assert.Equal(50.0, result.Steps[1].Rows, 9);
        Assert.Equal(5.0, result.Steps[1].Distinct, 9);
        Assert.Equal(810.0, result.TotalRows, 9);
    }
}
