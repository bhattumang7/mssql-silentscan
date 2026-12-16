using SilentScan.Core.Optimizer.Engine.Rules;

namespace SilentScan.Tests.Unit;

public sealed class AdaptiveJoinThresholdUnitTests
{
    [Fact]
    public void Solve_ReturnsTheAbscissaWhereTheTwoLinesCross()
    {
        var threshold = AdaptiveJoinThreshold.Solve(500000.0, x => 10.0 + (0.00001 * x), x => 2.0 + (0.0002 * x));
        Assert.Equal(8.0 / 0.00019, threshold, 3);
    }

    [Fact]
    public void Solve_UsesTheHigherStartingPointBelowTheCardinalityFloor()
    {
        var starts = new List<double>();
        AdaptiveJoinThreshold.Solve(50.0, x => { starts.Add(x); return x; }, x => 3.0 * x);
        Assert.Contains(10000.0, starts);
        Assert.DoesNotContain(1.0, starts);
    }

    [Fact]
    public void Solve_FallsBackToCardOneForParallelLines()
    {
        Assert.Equal(1.0, AdaptiveJoinThreshold.Solve(500000.0, x => 5.0 + (0.001 * x), x => 9.0 + (0.001 * x)));
    }

    [Fact]
    public void IsValid_RejectsThresholdsOutsideTheBuildCardinalityRange()
    {
        Assert.True(AdaptiveJoinThreshold.IsValid(17000.0, 208487.0, 0.0, 0.0));
        Assert.False(AdaptiveJoinThreshold.IsValid(208487.0, 208487.0, 0.0, 0.0));
        Assert.False(AdaptiveJoinThreshold.IsValid(1.0, 208487.0, 0.0, 0.0));
        Assert.False(AdaptiveJoinThreshold.IsValid(17000.0, 208487.0, 17000.0, 0.0));
        Assert.False(AdaptiveJoinThreshold.IsValid(double.PositiveInfinity, double.PositiveInfinity, 0.0, 0.0));
        Assert.False(AdaptiveJoinThreshold.IsValid(17000.0, 208487.0, 0.0, 100.0));
        Assert.True(AdaptiveJoinThreshold.IsValid(17000.0, 208487.0, 0.0, 17000.0));
    }

    [Fact]
    public void ScaledOutput_FloorsAtCardOne()
    {
        Assert.Equal(15.0, AdaptiveJoinThreshold.ScaledOutput(7458540.0, 497236.0, 1.0), 3);
        Assert.Equal(1.0, AdaptiveJoinThreshold.ScaledOutput(100.0, 1000.0, 1.0));
    }
}
