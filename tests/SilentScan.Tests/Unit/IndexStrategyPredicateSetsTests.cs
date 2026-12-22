using SilentScan.Core.Optimizer.Engine.Rules;

namespace SilentScan.Tests.Unit;

public sealed class IndexStrategyPredicateSetsTests
{
    private static IndexStrategyPartitionInput Input(
        bool forceSeek,
        bool inequalities = false,
        bool disjoint = false,
        byte referenceClass = 0,
        int kind = 2,
        int found = 1,
        params int[] excluded) =>
        new(
            forceSeek,
            excluded.ToHashSet(),
            [new IndexStrategyPredicateInfo(kind, 5)],
            _ => disjoint,
            _ => referenceClass,
            inequalities,
            () => new IndexStrategyInequalitySeeks([3], found));

    [Theory]
    [InlineData(2, 0, false, true)]
    [InlineData(2, 0x2f, false, false)]
    [InlineData(1, 0, false, false)]
    [InlineData(8, 0, true, true)]
    [InlineData(8, 0, false, false)]
    public void ForceSeekNeedsOneSeekablePredicate(int kind, int referenceClass, bool disjoint, bool expected)
    {
        var flag = 0;
        var input = Input(true, disjoint: disjoint, referenceClass: (byte)referenceClass, kind: kind);

        var actual = IndexStrategyPredicateSets.ProcessPartitionIndices(input, new HashSet<int> { 0 }, new HashSet<int>(), ref flag);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void ForceSeekFailsWithoutCandidates()
    {
        var flag = 0;

        Assert.False(IndexStrategyPredicateSets.ProcessPartitionIndices(Input(true), null, new HashSet<int>(), ref flag));
        Assert.False(IndexStrategyPredicateSets.ProcessPartitionIndices(
            Input(true, excluded: [0]), new HashSet<int> { 0 }, new HashSet<int>(), ref flag));
    }

    [Theory]
    [InlineData(1, 0, 1)]
    [InlineData(2, 0, 0)]
    [InlineData(1, 7, 7)]
    public void InequalitySeeksJoinBothSetsAndFlagASingleOne(int found, int initial, int expected)
    {
        var flag = initial;
        var seek = new HashSet<int> { 0 };
        var other = new HashSet<int>();

        Assert.True(IndexStrategyPredicateSets.ProcessPartitionIndices(Input(false, inequalities: true, found: found), seek, other, ref flag));

        Assert.Contains(3, seek);
        Assert.Equal(3, Assert.Single(other));
        Assert.Equal(expected, flag);
    }

    [Fact]
    public void PredicateIsRedundantWhenAGroupSetFitsInsideTheAvailableSet()
    {
        IReadOnlyList<IReadOnlyList<IReadOnlySet<int>?>?> groups =
        [
            [null, new HashSet<int> { 1, 2 }],
            null,
            [new HashSet<int> { 3 }],
        ];
        var redundant = new HashSet<int>();

        IndexStrategyPredicateSets.ConstructRedundantPredicateSet([0, 1, 2, 9], groups, new HashSet<int> { 1, 2 }, redundant);

        Assert.Equal(0, Assert.Single(redundant));
    }

    [Fact]
    public void NoPredicatesLeavesTheOutputEmpty()
    {
        var redundant = new HashSet<int>();

        IndexStrategyPredicateSets.ConstructRedundantPredicateSet(null, [], new HashSet<int>(), redundant);

        Assert.Empty(redundant);
    }
}
