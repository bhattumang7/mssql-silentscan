using SilentScan.Core.Catalog;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Predicates;

public sealed class SeekPrefixWalkerTests
{
    private static KeyColumnShape Equality(bool descending = false) => new(KeyPredicateClass.Equality, 1, descending);

    private static KeyColumnShape Points(int count, bool descending = false) => new(KeyPredicateClass.Points, count, descending);

    private static KeyColumnShape Range(bool descending = false) => new(KeyPredicateClass.Range, 0, descending);

    private static KeyColumnShape None(bool descending = false) => new(KeyPredicateClass.None, 0, descending);

    [Fact]
    public void EqualitiesThenRange_AcceptEveryColumnUpToTheRange_AndNothingAfter()
    {
        var walk = SeekPrefixWalker.Walk([Equality(), Range(), Equality()]);

        Assert.Equal([0, 1], walk.Accepted);
        Assert.Equal(1, walk.RangeOrdinal);
    }

    [Fact]
    public void RangeColumn_EndsThePrefix_SoALaterEqualityIsNotAccepted()
    {
        var walk = SeekPrefixWalker.Walk([Range(), Equality()]);

        Assert.Equal([0], walk.Accepted);
        Assert.Equal(0, walk.RangeOrdinal);
    }

    [Fact]
    public void PointListFollowedByAnOppositeDirectionColumn_StopsBeforeIt_EvenWhenItHasAnEquality()
    {
        var walk = SeekPrefixWalker.Walk([Points(2), Equality(descending: true)]);

        Assert.Equal([0], walk.Accepted);
        Assert.Equal(SeekPrefixStop.OppositeDirection, walk.Stop);
        Assert.Equal(1, walk.StopOrdinal);
    }

    [Fact]
    public void PointListFollowedByAnOppositeDirectionRange_SkipsTheRangeStep()
    {
        var walk = SeekPrefixWalker.Walk([Points(2), Range(descending: true)]);

        Assert.Equal([0], walk.Accepted);
        Assert.Null(walk.RangeOrdinal);
        Assert.Equal(SeekPrefixStop.OppositeDirection, walk.Stop);
    }

    [Fact]
    public void SingleEqualityBeforeAnOppositeDirectionColumn_KeepsTheSeekGoing()
    {
        var walk = SeekPrefixWalker.Walk([Equality(), Range(descending: true)]);

        Assert.Equal([0, 1], walk.Accepted);
        Assert.Equal(1, walk.RangeOrdinal);
    }

    [Fact]
    public void EqualityBetweenPointLists_DoesNotChangeTheDirectionTheNextColumnIsComparedWith()
    {
        var walk = SeekPrefixWalker.Walk([Points(2), Equality(), Equality(descending: true)]);

        Assert.Equal([0, 1], walk.Accepted);
        Assert.Equal(SeekPrefixStop.OppositeDirection, walk.Stop);
        Assert.Equal(2, walk.StopOrdinal);
    }

    [Fact]
    public void PointListsInTheSameDirection_ContinueTheSeek()
    {
        var walk = SeekPrefixWalker.Walk([Points(2, descending: true), Points(3, descending: true), Equality(descending: true)]);

        Assert.Equal([0, 1, 2], walk.Accepted);
    }

    [Fact]
    public void ProductOfPointCounts_AtTheCap_IsAccepted()
    {
        var walk = SeekPrefixWalker.Walk([Points(8), Points(8), Equality()]);

        Assert.Equal([0, 1, 2], walk.Accepted);
    }

    [Fact]
    public void ProductOfPointCounts_AboveTheCap_StopsBeforeTheOverflowingColumn()
    {
        var walk = SeekPrefixWalker.Walk([Points(9), Points(8), Equality()]);

        Assert.Equal([0], walk.Accepted);
        Assert.Equal(SeekPrefixStop.PointProductAboveCap, walk.Stop);
        Assert.Equal(1, walk.StopOrdinal);
    }

    [Fact]
    public void WithoutTheDirectionRule_AnOppositeDirectionColumnIsAccepted()
    {
        var walk = SeekPrefixWalker.Walk([Points(2), Range(descending: true)], honourDirection: false);

        Assert.Equal([0, 1], walk.Accepted);
        Assert.Equal(1, walk.RangeOrdinal);
    }

    [Fact]
    public void ColumnWithoutAPredicate_EndsThePrefix()
    {
        var walk = SeekPrefixWalker.Walk([Equality(), None(), Equality()]);

        Assert.Equal([0], walk.Accepted);
        Assert.Equal(SeekPrefixStop.NoSeekablePredicate, walk.Stop);
    }

    [Fact]
    public void UnclassifiedPredicate_EndsThePrefixAndIsReportedAsSuch()
    {
        var walk = SeekPrefixWalker.Walk([Equality(), new KeyColumnShape(KeyPredicateClass.Unclassified, 0, false), Equality()]);

        Assert.Equal([0], walk.Accepted);
        Assert.Equal(SeekPrefixStop.UnclassifiedPredicate, walk.Stop);
    }

    private static CatalogIndex Index(params string[] keys) =>
        new("IX", CatalogIndexKind.Index, IsUnique: false, keys, [], KeyColumnIsDescendingRaw: [.. keys.Select(_ => false)]);

    [Fact]
    public void BoundColumn_IsSoughtOnlyWhenItLeadsTheKey()
    {
        var index = Index("A", "B");

        Assert.True(SeekPrefixWalker.Seeks(index, "A", StringComparer.OrdinalIgnoreCase));
        Assert.False(SeekPrefixWalker.Seeks(index, "B", StringComparer.OrdinalIgnoreCase));
        Assert.True(SeekPrefixWalker.Seeks(index, column => column is "B" or "A"));
        Assert.False(SeekPrefixWalker.Seeks(index, column => column == "B"));
    }

    [Fact]
    public void EveryKeyColumnBound_SeeksEveryKeyOnlyWithoutAGap()
    {
        var index = Index("A", "B", "C");

        Assert.True(SeekPrefixWalker.SeeksEveryKey(index, _ => true));
        Assert.False(SeekPrefixWalker.SeeksEveryKey(index, column => column != "B"));
    }

    [Fact]
    public void IndexThatIsFilteredDisabledColumnstoreOrNotARowstoreKey_IsNotASeekStructure()
    {
        var index = Index("A");

        Assert.True(SeekPrefixWalker.IsSeekStructure(index));
        Assert.False(SeekPrefixWalker.IsSeekStructure(index with { IsFiltered = true }));
        Assert.False(SeekPrefixWalker.IsSeekStructure(index with { IsDisabled = true }));
        Assert.False(SeekPrefixWalker.IsSeekStructure(index with { IsColumnstore = true }));
        Assert.False(SeekPrefixWalker.IsSeekStructure(index with { IsXmlIndex = true }));
        Assert.False(SeekPrefixWalker.IsSeekStructure(index with { IsSpatialIndex = true }));
        Assert.False(SeekPrefixWalker.IsSeekStructure(index with { IsJsonIndex = true }));
        Assert.False(SeekPrefixWalker.IsSeekStructure(Index()));
        Assert.False(SeekPrefixWalker.Seeks(index with { IsFiltered = true }, "A", StringComparer.OrdinalIgnoreCase));
    }

    [Fact]
    public void IndexWalk_ReadsTheDescendingFlagsOfTheIndex()
    {
        var index = new CatalogIndex("IX", CatalogIndexKind.Index, IsUnique: false, ["A", "B"], [], KeyColumnIsDescendingRaw: [false, true]);
        var predicates = new Dictionary<string, KeyColumnPredicate>
        {
            ["A"] = new(KeyPredicateClass.Points, 2),
            ["B"] = new(KeyPredicateClass.Equality, 1),
        };

        var walk = SeekPrefixWalker.Walk(index, column => predicates.GetValueOrDefault(column));

        Assert.Equal([0], walk.Accepted);
        Assert.Equal(SeekPrefixStop.OppositeDirection, walk.Stop);
    }

    [Fact]
    public void AllKeyColumnsAccepted_ReportsTheKeyColumnsExhausted()
    {
        var walk = SeekPrefixWalker.Walk([Equality(), Equality()]);

        Assert.Equal([0, 1], walk.Accepted);
        Assert.Equal(SeekPrefixStop.KeyColumnsExhausted, walk.Stop);
        Assert.Null(walk.RangeOrdinal);
    }

    [Fact]
    public void HashIndex_RejectsDynamicRangeEquality()
    {
        var index = new CatalogIndex("IX_Hash", CatalogIndexKind.Index, IsUnique: false, ["A", "B"], [], IsHash: true);
        var predicates = new Dictionary<string, KeyColumnPredicate>
        {
            ["A"] = new(KeyPredicateClass.Equality, 1),
            ["B"] = new(KeyPredicateClass.Equality, 1, IsDynamicRange: true),
        };

        var walk = SeekPrefixWalker.Walk(index, column => predicates.GetValueOrDefault(column));

        Assert.Empty(walk.Accepted);
        Assert.Equal(SeekPrefixStop.NoSeekablePredicate, walk.Stop);
    }
}
