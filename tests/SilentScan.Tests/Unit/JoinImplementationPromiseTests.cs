using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine;

namespace SilentScan.Tests.Unit;

public sealed class JoinImplementationPromiseTests
{
    [Theory]
    [InlineData(1.0, 1.0, 450)]
    [InlineData(500.0, 10.0, 430)]
    [InlineData(1e20, 1.0, 200)]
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
    [InlineData(true, false, true, true)]
    [InlineData(true, true, true, false)]
    [InlineData(false, false, true, false)]
    [InlineData(true, false, false, false)]
    public void MirroredLoopsAreSkippedOnlyWhenTheOneRowSideIsInner(bool mirror, bool outerOne, bool innerOne, bool expected) =>
        Assert.Equal(expected, JoinImplementationPromise.SkipsMirroredLoops(mirror, outerOne, innerOne));

    [Fact]
    public void TraceFlagsDisableOneSideOfOuterJoins()
    {
        Assert.True(JoinImplementationPromise.IsDisabledBySide(JoinKind.LeftOuter, disableLeftJoins: true, disableRightJoins: false));
        Assert.False(JoinImplementationPromise.IsDisabledBySide(JoinKind.LeftOuter, disableLeftJoins: false, disableRightJoins: true));
        Assert.True(JoinImplementationPromise.IsDisabledBySide(JoinKind.RightOuter, disableLeftJoins: false, disableRightJoins: true));
        Assert.False(JoinImplementationPromise.IsDisabledBySide(JoinKind.Inner, disableLeftJoins: true, disableRightJoins: true));
    }

    [Fact]
    public void SortLeavesTheOriginalMergeOfAnOuterJoinBeforeTheCommutedOne()
    {
        List<(string Name, int Promise)> moves =
        [
            ("merge RL", 434), ("hash RL", 436),
            ("loops LR", 431), ("merge LR", 434), ("hash LR", 436),
        ];

        JoinImplementationPromise.SortByPromise(moves, move => move.Promise);

        Assert.Equal(["hash RL", "hash LR", "merge LR", "merge RL", "loops LR"], moves.Select(move => move.Name));
    }
}
