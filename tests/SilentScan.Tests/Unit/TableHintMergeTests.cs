using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class TableHintMergeTests
{
    [Theory]
    [InlineData(0x40UL, 0x40UL)]
    [InlineData(0x80000000UL, 0x100UL)]
    [InlineData(0x100000UL, 0x100040UL)]
    public void ParsedLockFlagsDeriveTheEffectiveFlags(ulong parsed, ulong effective)
    {
        var hints = TableHintState.FromLockFlags(parsed);

        Assert.Equal((parsed, effective, -1), (hints.ParsedFlags, hints.EffectiveFlags, hints.TargetIndexId));
    }

    [Fact]
    public void ASampleHintIsTakenOnce()
    {
        var errors = new BindErrors();
        var list = new TableHintState();
        var sample = new TableHintState { EffectiveFlags = 0x2000, SampleSize = 5 };

        Assert.True(list.TryAddHint(sample, errors));
        Assert.False(list.TryAddHint(sample, errors));

        Assert.Equal((0x2000UL, 5f), (list.EffectiveFlags, list.SampleSize));
        Assert.Equal([(1017, (int?)15, (int?)1)], Raised(errors));
    }

    [Theory]
    [InlineData(3, 0U, 1)]
    [InlineData(-1, 4U, 2)]
    public void ATargetIsTakenOnce(int index, uint partition, int state)
    {
        var errors = new BindErrors();
        var list = new TableHintState();
        var item = new TableHintState { EffectiveFlags = 1, TargetIndexId = index, TargetPartitionOrdinal = partition };

        Assert.True(list.TryAddHint(item, errors));
        Assert.False(list.TryAddHint(item, errors));

        Assert.Equal((0UL, index, partition), (list.EffectiveFlags, list.TargetIndexId, list.TargetPartitionOrdinal));
        Assert.Equal([(8603, (int?)16, (int?)state)], Raised(errors));
    }

    [Fact]
    public void ForcedCardinalityAndRedistributeSetOnlyTheirOwnBit()
    {
        var errors = new BindErrors();
        var list = new TableHintState();

        list.TryAddHint(new TableHintState { EffectiveFlags = 0x80000, ParsedFlags = 0x80000, ForcedCardinality = 7 }, errors);
        list.TryAddHint(new TableHintState { EffectiveFlags = 0x800000000, RedistributePrefix = 3 }, errors);

        Assert.Equal((0x800080000UL, 0x80000UL, 7d, 3u), (list.EffectiveFlags, list.ParsedFlags, list.ForcedCardinality, list.RedistributePrefix));
        Assert.Empty(errors.Raised);
    }

    [Theory]
    [InlineData(false, false, 1068)]
    [InlineData(false, true, 10747)]
    [InlineData(true, false, 10747)]
    [InlineData(true, true, 10748)]
    public void AddingASecondIndexListIsRefused(bool firstSeeks, bool secondSeeks, int number)
    {
        var errors = new BindErrors();
        var list = new TableHintState();

        Assert.True(list.TryAddHint(Indexed(firstSeeks, errors), errors));
        Assert.False(list.TryAddHint(Indexed(secondSeeks, errors), errors));

        Assert.Equal([(number, (int?)15, (int?)1)], Raised(errors));
    }

    [Fact]
    public void ASecondArchiveOverrideIsRefused()
    {
        var errors = new BindErrors();
        var list = new TableHintState();

        list.TryAddHint(new TableHintState { ArchiveOverride = 1 }, errors);
        list.TryAddHint(new TableHintState { ArchiveOverride = 2 }, errors);
        list.MergeWith(new TableHintState { ArchiveOverride = 2 }, errors);

        Assert.Equal(1, list.ArchiveOverride);
        Assert.Equal([(10772, (int?)15, (int?)2), (10772, (int?)15, (int?)1)], Raised(errors));
    }

    [Fact]
    public void MergingAppendsIndexListsAndOrsTheFlags()
    {
        var errors = new BindErrors();
        var list = Indexed(false, errors);
        list.EffectiveFlags = 1;

        list.MergeWith(Indexed(false, errors), errors);

        Assert.Equal((1UL, 2, 1UL, 2UL), (list.EffectiveFlags, list.Indexes.Count, list.IndexHintWord, list.IndexHintTail));
        Assert.Empty(errors.Raised);
    }

    [Fact]
    public void MergingTakesTheValuesTheOtherHintCarries()
    {
        var list = new TableHintState { SampleSize = 2 };

        list.MergeWith(
            new TableHintState
            {
                EffectiveFlags = 0x800000000 | 0x20000000 | 0x80000,
                SpatialMaxCells = 9,
                ForcedCardinality = 4,
                RedistributePrefix = 2,
                TargetIndexId = 6,
                TargetPartitionOrdinal = 8,
                SampleSize = 5,
            },
            new BindErrors());

        Assert.Equal(
            (9, 4d, 2u, 6, 8u, 2f),
            (list.SpatialMaxCells, list.ForcedCardinality, list.RedistributePrefix, list.TargetIndexId, list.TargetPartitionOrdinal, list.SampleSize));
    }

    [Fact]
    public void ACopyKeepsTheIndexList()
    {
        var errors = new BindErrors();
        var hints = Indexed(true, errors);

        var copy = hints.Copy();
        copy.AddIndexHint(new IndexHint("j", -1));

        Assert.Equal((1, 2, 1U), (hints.Indexes.Count, copy.Indexes.Count, copy.IndexHintCount));
        Assert.Equal(["id"], copy.SeekColumns);
    }

    [Fact]
    public void MergedTableHintsRememberAnIndexHint()
    {
        var errors = new BindErrors();
        var table = new TableBinding();

        table.MergeHints(null, errors);
        Assert.Null(table.Hints);

        table.MergeHints(new TableHintState { EffectiveFlags = 1 }, errors);
        Assert.False(table.HasIndexHint);

        table.MergeHints(Indexed(false, errors), errors);

        Assert.True(table.HasIndexHint);
        Assert.Equal((1UL, 1), (table.Hints!.EffectiveFlags, table.Hints.Indexes.Count));
    }

    [Theory]
    [InlineData(0, 0x840UL)]
    [InlineData(1, 0UL)]
    [InlineData(2, 0x840UL)]
    public void AddedViewHintsFollowTheUnionCursor(int cursor, ulong added)
    {
        var errors = new BindErrors();
        var table = new TableBinding { Hints = new TableHintState(), UnionCursorState = cursor };
        var source = Indexed(true, errors);
        source.EffectiveFlags = 0x840;

        table.AddHints(source, errors);

        Assert.Equal((added, cursor == 2 ? 1 : 0), (table.Hints.EffectiveFlags, table.Hints.Indexes.Count));
        Assert.Empty(errors.Raised);
    }

    [Fact]
    public void ConflictingViewHintsAreReportedTwice()
    {
        var errors = new BindErrors();
        var table = new TableBinding { Hints = new TableHintState { EffectiveFlags = 0x40 }, DisplayName = "t" };

        table.AddHints(new TableHintState { EffectiveFlags = 0x8 }, errors);

        Assert.Equal([(4138, (int?)16, (int?)1), (4138, (int?)25, (int?)1)], Raised(errors));
    }

    [Fact]
    public void AnAddedSampleHintReplacesTheTableHints()
    {
        var errors = new BindErrors();
        var table = new TableBinding { Hints = new TableHintState { ParsedFlags = 1, EffectiveFlags = 1 } };

        table.AddSampleHint(new TableHintState { SampleSize = 3 }, errors);

        Assert.Equal((0x2000UL, 0UL, 3f), (table.Hints.EffectiveFlags, table.Hints.ParsedFlags, table.Hints.SampleSize));
        Assert.Empty(errors.Raised);

        table.AddSampleHint(new TableHintState { SampleSize = 4 }, errors);

        Assert.Equal(4f, table.Hints.SampleSize);
        Assert.Equal([(1047, (int?)15, (int?)1), (1047, (int?)25, (int?)1)], Raised(errors));
    }

    private static TableHintState Indexed(bool seeks, BindErrors errors)
    {
        var hints = new TableHintState();
        hints.AddIndexHint(new IndexHint("i", -1));
        if (seeks)
        {
            hints.SetSeekColumns(["id"], errors);
        }

        return hints;
    }

    private static IEnumerable<(int, int?, int?)> Raised(BindErrors errors) =>
        errors.Raised.Select(error => (error.Number, error.Severity, error.State));
}
