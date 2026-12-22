using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class MultiPartSetTargetTests
{
    private static readonly MultiPartReading None = new(false, 0);

    [Fact]
    public void Decide_AnAmbiguousFirstReading_LeavesTheItemAlone()
    {
        Assert.Equal(MultiPartTargetOutcome.Unchanged, MultiPartSetTarget.Decide(2, new MultiPartReading(false, MultiPartSetTarget.AmbiguousDepth), None, false));
    }

    [Fact]
    public void Decide_AnAmbiguousQualifiedReading_LeavesTheItemAlone()
    {
        Assert.Equal(MultiPartTargetOutcome.Unchanged, MultiPartSetTarget.Decide(2, None, new MultiPartReading(false, MultiPartSetTarget.AmbiguousDepth), false));
    }

    [Fact]
    public void Decide_OnlyTheQualifiedReadingBinds_ReplacesTheTarget()
    {
        Assert.Equal(MultiPartTargetOutcome.QualifiedColumn, MultiPartSetTarget.Decide(2, None, new MultiPartReading(true, 2), false));
    }

    [Fact]
    public void Decide_OnlyThePropertyReadingBinds_BuildsAPropertyUpdate()
    {
        Assert.Equal(MultiPartTargetOutcome.PropertyUpdate, MultiPartSetTarget.Decide(3, new MultiPartReading(true, 3), None, false));
    }

    [Fact]
    public void Decide_BothReadingsBind_RaisesTheAmbiguityError()
    {
        var outcome = MultiPartSetTarget.Decide(2, new MultiPartReading(true, 2), new MultiPartReading(true, 2), false);

        Assert.Equal(MultiPartTargetOutcome.BothReadingsBind, outcome);
        Assert.Equal(326, MultiPartSetTarget.ErrorOf(outcome));
    }

    [Fact]
    public void Decide_NeitherBindsAndDepthsAreEqual_RaisesCannotBeBound()
    {
        var outcome = MultiPartSetTarget.Decide(2, new MultiPartReading(false, 0), new MultiPartReading(false, 0), false);

        Assert.Equal(4104, MultiPartSetTarget.ErrorOf(outcome));
    }

    [Fact]
    public void Decide_NeitherBindsButThePropertyReadingGoesDeeper_BuildsAPropertyUpdate()
    {
        Assert.Equal(MultiPartTargetOutcome.PropertyUpdate, MultiPartSetTarget.Decide(3, new MultiPartReading(false, 2), new MultiPartReading(false, 1), false));
    }

    [Theory]
    [InlineData(false, 4104)]
    [InlineData(true, 200)]
    public void Decide_NeitherBindsAndTheQualifiedReadingGoesDeeper_ReportsByWhetherTheQueryAlreadyHasErrors(bool queryHasErrors, int expected)
    {
        var outcome = MultiPartSetTarget.Decide(2, new MultiPartReading(false, 0), new MultiPartReading(false, 1), queryHasErrors);

        Assert.Equal(expected, MultiPartSetTarget.ErrorOf(outcome));
    }

    [Fact]
    public void Decide_MoreThanFourParts_NeverTriesTheQualifiedReading()
    {
        var outcome = MultiPartSetTarget.Decide(5, new MultiPartReading(false, 0), new MultiPartReading(true, 3), false);

        Assert.Equal(MultiPartTargetOutcome.CannotBeBound, outcome);
    }
}
