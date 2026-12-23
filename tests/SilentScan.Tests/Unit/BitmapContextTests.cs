using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class BitmapContextTests
{
    private static readonly ColRefId Names = new(1);

    private static readonly ColRefId Big = new(2);

    [Theory]
    [InlineData(400.0, 0.002)]
    [InlineData(8000.0, 0.04)]
    [InlineData(40000.0, 0.2)]
    [InlineData(100000.0, 0.5)]
    [InlineData(160000.0, 1.0)]
    public void Probability_is_the_semi_join_share_up_to_the_maximum(double semiJoinCard, double expected) =>
        Assert.Equal(expected, BitmapContext.Probability(200000.0, semiJoinCard, 1.0), 10);

    [Theory]
    [InlineData(0.002, -3)]
    [InlineData(0.04, -1)]
    [InlineData(0.2, -1)]
    [InlineData(0.5, 0)]
    public void The_exponent_is_the_rounded_power_of_ten(double probability, int expected) =>
        Assert.Equal(expected, BitmapContext.Exponent(probability));

    [Fact]
    public void A_bitmap_reaches_the_table_of_its_key_through_a_lower_join()
    {
        var pushed = BitmapContext.Empty.WithBitmap([Names], 0.002, false);

        var names = pushed.Inherit([Names], [Big], false, 170);
        var big = pushed.Inherit([Big], [Names], false, 170);

        Assert.Equal(200.0, 200000.0 * pushed.Inherit([Names, Big], [], false, 170).Factor, 6);
        Assert.Equal(200.0, 200000.0 * names.Factor, 6);
        Assert.Same(BitmapContext.Empty, big);
    }

    [Fact]
    public void A_table_in_both_children_gives_each_half_of_its_exponent()
    {
        var pushed = BitmapContext.Empty.WithBitmap([Names], 0.01, false);

        var shared = pushed.Inherit([Names], [Names], false, 170);

        Assert.Equal(-1, shared.Total);
        Assert.Empty(shared.Tables);
        Assert.Equal(-2, pushed.Inherit([Names], [Names], false, 140).Total);
    }

    [Fact]
    public void Key_columns_of_two_tables_leave_the_context_unchanged()
    {
        Assert.Same(BitmapContext.Empty, BitmapContext.Empty.WithBitmap([Names, Big], 0.01, false));
        Assert.Equal(-2, BitmapContext.Empty.WithBitmap([null], 0.01, false).LocalTotal);
    }

    [Fact]
    public void Removing_the_local_part_keeps_only_the_second_numbers_of_reduced_tables()
    {
        var local = BitmapContext.Empty.WithBitmap([Names], 0.01, false);
        var both = local.WithBitmap([Names], 0.1, true);

        Assert.Same(BitmapContext.Empty, local.RemoveLocal());
        Assert.Equal(-1, both.RemoveLocal().Total);
        Assert.Equal(-3, both.Total);
    }

    [Theory]
    [InlineData(JoinKind.LeftOuter, true, false)]
    [InlineData(JoinKind.RightOuter, false, true)]
    [InlineData(JoinKind.FullOuter, false, false)]
    [InlineData(JoinKind.Inner, true, true)]
    public void The_join_type_decides_which_child_takes_the_bitmap(JoinKind kind, bool first, bool second)
    {
        Assert.Equal(first, BitmapContext.CanPush(kind, 0, true, 170));
        Assert.Equal(second, BitmapContext.CanPush(kind, 1, true, 170));
    }

    [Fact]
    public void A_bitmap_that_does_not_reduce_leaves_the_request_unchanged()
    {
        var plain = RequiredProperties.AnyParallel;
        var same = plain with { Bitmaps = BitmapContext.Empty.WithBitmap([Names], 0.5, false) };

        Assert.Equal(plain, same);
        Assert.Equal(plain.GetHashCode(), same.GetHashCode());
    }

    [Fact]
    public void Requests_with_different_bitmap_contexts_keep_separate_winners()
    {
        var plain = RequiredProperties.AnyParallel;
        var reduced = plain with { Bitmaps = BitmapContext.Empty.WithBitmap([Names], 0.1, false) };
        var again = plain with { Bitmaps = BitmapContext.Empty.WithBitmap([Names], 0.1, false) };
        var further = plain with { Bitmaps = reduced.Bitmaps.WithBitmap([Names], 0.1, false) };

        Assert.NotEqual(plain, reduced);
        Assert.NotEqual(reduced, further);
        Assert.Equal(reduced, again);
        Assert.Equal(reduced.GetHashCode(), again.GetHashCode());
    }

    [Fact]
    public void An_empty_context_changes_no_row_count()
    {
        Assert.Equal(123.4, BitmapContext.Empty.Reduce(123.4));
        Assert.Equal(0.5, BitmapContext.Empty.Reduce(0.5));
        Assert.Same(BitmapContext.Empty, BitmapContext.Empty.Inherit([Names], [Big], false, 170));
    }

    [Fact]
    public void A_string_key_bitmap_keeps_its_probe_filter_without_reducing_rows()
    {
        var pushed = BitmapContext.Empty.WithBitmap([Names], 0.5, false, true);
        var inherited = pushed.Inherit([Names, Big], [], false, 170);

        Assert.Equal(200000.0, inherited.Reduce(200000.0));
        Assert.Equal([Names], inherited.ProbeFilterTables);
        Assert.Empty(pushed.Inherit([Big], [Names], false, 170).ProbeFilterTables);
    }
}
