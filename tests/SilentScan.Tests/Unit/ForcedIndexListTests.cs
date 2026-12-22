using SilentScan.Core.Optimizer.Ir;
using Xunit;

namespace SilentScan.Tests.Unit;

public sealed class ForcedIndexListTests
{
    private const uint Any = 0xffffffff;

    private static ForcedIndexEntry Entry(uint table, int scope, uint index, int kind, byte flag16 = 0, byte flag17 = 0) =>
        new(table, scope, index, kind, new ForcedIndexOptions(1, 2, flag16, flag17, 3, 4));

    private static bool Use(ForcedIndexEntry entry, uint index, int set, bool flagged, uint table = 5, int scope = 7) =>
        new ForcedIndexList([entry]).TryUseIndex(table, scope, index, set, flagged, out _, out _);

    [Fact]
    public void Missing_table_clears_outputs()
    {
        var list = new ForcedIndexList([Entry(5, 7, 1, 0)]);
        Assert.False(list.TryUseIndex(6, 7, 1, 0, false, out var options, out var entry));
        Assert.Null(entry);
        Assert.Equal(default, options);
        Assert.False(new ForcedIndexList([]).TryUseIndex(5, 7, 1, 0, false, out _, out _));
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(1, false)]
    [InlineData(0, false)]
    public void Kind_two_matches_only_the_hinted_set(int set, bool expected) =>
        Assert.Equal(expected, Use(Entry(5, 0, 0, 2), 99, set, false));

    [Theory]
    [InlineData(0, true, false)]
    [InlineData(1, true, true)]
    [InlineData(2, true, true)]
    [InlineData(1, false, false)]
    public void Kind_one_needs_a_set_and_the_flag(int set, bool flagged, bool expected) =>
        Assert.Equal(expected, Use(Entry(5, 0, 0, 1), 99, set, flagged));

    [Theory]
    [InlineData(7, 3u, true)]
    [InlineData(8, 3u, false)]
    [InlineData(7, 4u, false)]
    public void Other_kinds_match_scope_and_index(int scope, uint index, bool expected) =>
        Assert.Equal(expected, Use(Entry(5, 7, 3, 0), index, 0, false, scope: scope));

    [Theory]
    [InlineData(0, 0, 3u, false)]
    [InlineData(1, 0, 3u, true)]
    [InlineData(0, 1, 3u, true)]
    [InlineData(0, 0, 0xffffffffu, true)]
    public void Any_index_uses_the_flags_or_the_id(int flag16, int flag17, uint id, bool expected) =>
        Assert.Equal(expected, Use(Entry(5, 7, id, 0, (byte)flag16, (byte)flag17), Any, 0, false));

    [Fact]
    public void Flags_are_ignored_for_a_specific_index() =>
        Assert.False(Use(Entry(5, 7, 3, 0, 1, 1), 4, 0, false));

    [Fact]
    public void A_rejected_entry_does_not_stop_the_walk()
    {
        var second = Entry(5, 7, 3, 0);
        var list = new ForcedIndexList([Entry(5, 0, 0, 2), second]);
        Assert.True(list.TryUseIndex(5, 7, 3, 0, false, out var options, out var entry));
        Assert.Same(second, entry);
        Assert.Equal(second.Options, options);
    }

    [Fact]
    public void Base_index_returns_the_entry_id_or_leaves_it()
    {
        var list = new ForcedIndexList([Entry(5, 7, 3, 0, 1)]);
        uint id = 42;
        Assert.False(list.TryFindBaseIndex(6, 7, ref id, out _));
        Assert.Equal(42u, id);
        Assert.True(list.TryFindBaseIndex(5, 7, ref id, out var options));
        Assert.Equal(3u, id);
        Assert.Equal(1, options.Flag16);
    }

    [Fact]
    public void Base_index_never_takes_the_set_kinds()
    {
        uint id = 1;
        Assert.False(new ForcedIndexList([Entry(5, 7, 3, 1), Entry(5, 7, 3, 2)]).TryFindBaseIndex(5, 7, ref id, out _));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public void Query_level_stats_gate(bool feature, bool trace, bool expected) =>
        Assert.Equal(expected, MissingIndexStatsGate.CollectsQueryLevelStats(feature, trace));
}
