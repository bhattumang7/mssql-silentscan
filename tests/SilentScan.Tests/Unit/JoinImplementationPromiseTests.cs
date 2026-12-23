using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine;

namespace SilentScan.Tests.Unit;

public sealed class JoinImplementationPromiseTests
{
    [Theory]
    [InlineData(1.0, 1.0, 450)]
    [InlineData(500.0, 10.0, 430)]
    [InlineData(1e20, 1.0, 200)]
    [InlineData(double.NaN, 1.0, 450)]
    public void SizeBaseFallsWithTheLargerInput(double first, double second, int expected) =>
        Assert.Equal(expected, JoinImplementationPromise.SizeBase(first, second));

    [Fact]
    public void LoopsPromiseIsLowForAnInnerJoinWithMoreThanOneOuterRow()
    {
        Assert.Equal(49, JoinImplementationPromise.Loops(500.0, 500.0, outerAtMostOneRow: false, innerJoin: true));
        Assert.Equal(431, JoinImplementationPromise.Loops(500.0, 500.0, outerAtMostOneRow: false, innerJoin: false));
        Assert.Equal(457, JoinImplementationPromise.Loops(1.0, 1.0, outerAtMostOneRow: true, innerJoin: true));
    }

    [Fact]
    public void HashPromiseIsLowerForALargeBuildInput()
    {
        Assert.Equal(436, JoinImplementationPromise.Hash(500.0, 500.0));
        Assert.Equal(JoinImplementationPromise.SizeBase(20_000.0, 1.0) + 3, JoinImplementationPromise.Hash(20_000.0, 1.0));
    }

    [Theory]
    [InlineData(true, 500L, 1, 500.0, 1L, 1, 1.0, true)]
    [InlineData(true, 1L, 1, 1.0, 1L, 1, 1.0, false)]
    [InlineData(false, 500L, 1, 500.0, 1L, 1, 1.0, false)]
    [InlineData(true, 500L, 1, 500.0, 500L, 1, 500.0, false)]
    [InlineData(true, 500L, 1, 10.0, 500L, 2, 500.0, true)]
    [InlineData(true, 500L, 2, 500.0, 500L, 1, 10.0, false)]
    [InlineData(true, 500L, 2, 500.0, 500L, 2, 10.0, true)]
    [InlineData(true, 500L, 2, 10.0, 500L, 2, 500.0, false)]
    public void MirroredLoopsAreSkippedByRowsAndTableCounts(
        bool mirrored, long outerMax, int outerTables, double outerRows, long innerMax, int innerTables, double innerRows, bool expected) =>
        Assert.Equal(expected, JoinImplementationPromise.SkipsMirroredLoops(
            mirrored, new LoopsJoinSide(outerMax, outerTables, outerRows), new LoopsJoinSide(innerMax, innerTables, innerRows)));

    [Theory]
    [InlineData(true, 500.0, 499.0, 1, true)]
    [InlineData(true, 500.0, 500.0, 1, false)]
    [InlineData(true, 500.0, 200.0, 4, false)]
    [InlineData(true, 900.0, 200.0, 4, true)]
    [InlineData(false, 500.0, 10.0, 1, false)]
    public void MirroredHashIsSkippedWhenTheBuildRowsExceedProbeRowsTimesDop(
        bool mirrored, double buildRows, double probeRows, int degreeOfParallelism, bool expected) =>
        Assert.Equal(expected, JoinImplementationPromise.SkipsMirroredHash(mirrored, buildRows, probeRows, degreeOfParallelism));

    [Fact]
    public void TraceFlagsDisableOneSideOfOuterJoins()
    {
        Assert.True(JoinImplementationPromise.IsDisabledBySide(JoinKind.LeftOuter, disableLeftJoins: true, disableRightJoins: false));
        Assert.False(JoinImplementationPromise.IsDisabledBySide(JoinKind.LeftOuter, disableLeftJoins: false, disableRightJoins: true));
        Assert.True(JoinImplementationPromise.IsDisabledBySide(JoinKind.RightOuter, disableLeftJoins: false, disableRightJoins: true));
        Assert.False(JoinImplementationPromise.IsDisabledBySide(JoinKind.Inner, disableLeftJoins: true, disableRightJoins: true));
        Assert.True(JoinImplementationPromise.IsDisabledBySide(JoinKind.RightSemi, disableLeftJoins: false, disableRightJoins: true));
        Assert.True(JoinImplementationPromise.IsDisabledBySide(JoinKind.RightAntiSemi, disableLeftJoins: false, disableRightJoins: true));
        Assert.False(JoinImplementationPromise.IsDisabledBySide(JoinKind.RightSemi, disableLeftJoins: true, disableRightJoins: false));
    }
}
