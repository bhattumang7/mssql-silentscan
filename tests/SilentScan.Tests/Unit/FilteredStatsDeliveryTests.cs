using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class FilteredStatsDeliveryTests
{
    private static readonly SqlType IntType = new(SqlTypeCategory.Int);

    private static readonly string[] Names = ["A", "B", "C", "D", "E"];

    [Fact]
    public void The_narrower_filter_is_chosen_for_a_column()
    {
        var run = Deliver(
            [Stat("Wide", "A", "([B]=(1))", 500), Stat("Narrow", "A", "([B]=(1) AND [C]=(2))", 100)],
            ("A", 1), ("B", 1), ("C", 2));

        Assert.Equal("Narrow", run.Delivery.Columns[run.Columns["A"]].Statistic.Name);
        Assert.Equal(0.1, run.Delivery.FilterSelectivity, 10);
        Assert.Equal(2, run.Delivery.FilterColumns.Count);
    }

    [Theory]
    [InlineData(100, 100, 1000, 200, 200, 2000)]
    [InlineData(100, 50, 1000, 100, 100, 1000)]
    public void Equal_filter_selectivity_on_one_column_is_declined(
        long firstRows, long firstSampled, long firstUnfiltered, long secondRows, long secondSampled, long secondUnfiltered) =>
        Assert.Throws<UnmodeledEstimateException>(() => Deliver(
            [
                Stat("First", "A", "([B]=(1))", firstRows, firstSampled, firstUnfiltered),
                Stat("Second", "A", "([B]=(1))", secondRows, secondSampled, secondUnfiltered),
            ],
            ("A", 1), ("B", 1)));

    [Fact]
    public void A_full_tie_on_one_column_is_declined() =>
        Assert.Throws<UnmodeledEstimateException>(() => Deliver(
            [Stat("First", "A", "([B]=(1))", 100), Stat("Second", "A", "([B]=(1))", 100)],
            ("A", 1), ("B", 1)));

    [Fact]
    public void A_wider_filter_on_the_column_itself_multiplies_its_histogram_by_the_filter_selectivity()
    {
        var run = Deliver([Stat("Wide", "A", "([A]>(3))", 500)], ("A", 5), ("B", 1));

        var source = run.Delivery.Columns[run.Columns["A"]];
        Assert.False(source.IsExact);
        Assert.Equal(0.5, source.Multiplier, 10);
        Assert.Empty(run.Delivery.FilterColumns);
    }

    [Fact]
    public void A_wider_filter_on_another_column_has_no_multiplier()
    {
        var run = Deliver([Stat("Wide", "A", "([B]>(3))", 500)], ("A", 1), ("B", 5));

        Assert.Equal(1.0, run.Delivery.Columns[run.Columns["A"]].Multiplier, 10);
        Assert.Empty(run.Delivery.FilterColumns);
    }

    [Fact]
    public void The_statistic_on_the_column_itself_beats_the_one_filtered_on_another_column()
    {
        var run = Deliver(
            [Stat("Other", "A", "([B]=(1))", 100), Stat("Own", "A", "([A]>(0))", 500)],
            ("A", 1), ("B", 1));

        Assert.Equal("Own", run.Delivery.Columns[run.Columns["A"]].Statistic.Name);
        Assert.Equal(0.1, run.Delivery.FilterSelectivity, 10);
    }

    [Fact]
    public void A_statistic_that_was_never_built_counts_as_in_use_without_a_histogram()
    {
        var never = new CatalogStatisticsInfo("Never", false, false, ["A"], FilterDefinition: "([B]=(1))");
        var run = Deliver([never], ("A", 1), ("B", 1));

        Assert.True(run.Delivery.InUse);
        Assert.Empty(run.Delivery.Columns);
        Assert.Empty(run.Delivery.FilterColumns);
    }

    [Fact]
    public void A_second_single_column_filter_on_another_column_is_applied_too()
    {
        var run = Deliver(
            [Stat("First", "A", "([B]=(1))", 100), Stat("Second", "C", "([D]=(1))", 200)],
            ("A", 1), ("B", 1), ("C", 1), ("D", 1));

        Assert.Equal(0.02, run.Delivery.FilterSelectivity, 10);
        Assert.Equal(2, run.Delivery.FilterColumns.Count);
    }

    [Theory]
    [InlineData(1, 2, "Second")]
    [InlineData(2, 1, "First")]
    public void Equal_filter_selectivity_is_won_by_the_later_update(int firstDay, int secondDay, string expected)
    {
        var run = Deliver(
            [
                Stat("First", "A", "([B]=(1))", 100, updated: new DateTime(2026, 1, firstDay, 0, 0, 0, DateTimeKind.Utc)),
                Stat("Second", "A", "([B]=(1))", 100, updated: new DateTime(2026, 1, secondDay, 0, 0, 0, DateTimeKind.Utc)),
            ],
            ("A", 1), ("B", 1));

        Assert.Equal(expected, run.Delivery.Columns[run.Columns["A"]].Statistic.Name);
    }

    [Fact]
    public void A_shared_filter_is_applied_once_and_both_columns_are_delivered()
    {
        var run = Deliver(
            [Stat("First", "A", "([B]=(1))", 100), Stat("Second", "C", "([B]=(1))", 100)],
            ("A", 1), ("B", 1), ("C", 1));

        Assert.Equal(2, run.Delivery.Columns.Count);
        Assert.Equal(0.1, run.Delivery.FilterSelectivity, 10);
    }

    [Fact]
    public void A_disjoint_filter_of_two_columns_is_applied_too()
    {
        var run = Deliver(
            [Stat("First", "A", "([B]=(1))", 100), Stat("Second", "C", "([D]=(1) AND [E]=(1))", 200)],
            ("A", 1), ("B", 1), ("C", 1), ("D", 1), ("E", 1));

        Assert.Equal(0.02, run.Delivery.FilterSelectivity, 10);
        Assert.Equal(3, run.Delivery.FilterColumns.Count);
    }

    [Fact]
    public void A_filter_the_predicate_does_not_imply_is_not_used() =>
        Assert.False(Deliver([Stat("Other", "A", "([B]=(1))", 100)], ("A", 1), ("B", 2)).Delivery.InUse);

    [Fact]
    public void A_column_the_predicate_does_not_ask_for_is_not_used() =>
        Assert.False(Deliver([Stat("Unasked", "C", "([B]=(1))", 100)], ("A", 1), ("B", 1)).Delivery.InUse);

    [Theory]
    [InlineData(120, false)]
    [InlineData(160, true)]
    public void A_statistic_filtered_on_its_own_column_depends_on_the_compatibility_level(int level, bool inUse) =>
        Assert.Equal(inUse, Deliver(level, [Stat("Own", "A", "([A]=(1))", 100)], [("A", 1)]).Delivery.InUse);

    private static CatalogStatisticsInfo Stat(string name, string column, string filter, long rows, long? sampled = null, long unfiltered = 1000, DateTime? updated = null) =>
        new(
            name, false, false, [column], FilterDefinition: filter,
            Properties: new CatalogStatisticsProperties(rows, sampled ?? rows, 1, unfiltered, 0, updated),
            HistogramStepsRaw: [new CatalogHistogramStep(1, "1", 0.0, rows, 0.0, 1.0)]);

    private static (FilteredStatsDelivery Delivery, Dictionary<string, ColRefId> Columns) Deliver(
        CatalogStatisticsInfo[] statistics,
        params (string Column, int Value)[] predicate) =>
        Deliver(160, statistics, predicate);

    private static (FilteredStatsDelivery Delivery, Dictionary<string, ColRefId> Columns) Deliver(
        int level,
        CatalogStatisticsInfo[] statistics,
        (string Column, int Value)[] predicate)
    {
        var options = CardinalityModelOptions.New(level);
        var table = new CatalogTable(
            "dbo", "T", CatalogTableKind.Table,
            [.. Names.Select(name => new CatalogColumn(name, IntType, false, false, false, false))],
            [], "t.sql", 1, RowCount: 1000, Statistics: statistics);
        var colRefs = new ColRefTable();
        var columns = new Dictionary<string, ColRefId>();
        for (var i = 0; i < Names.Length; i++)
        {
            columns[Names[i]] = colRefs.AllocateBaseColumn(table, table.Columns[i], "t");
        }

        var stats = EngineStatsState.FromTable(
            table, [.. Names.Select(name => new ColumnBinding(name, columns[name]))], colRefs, catalog: null, options);
        var comparisons = predicate
            .Select(term => (ScalarOp)new ScaComp(ComparisonOperator.Equal, new ScaColRef(columns[term.Column]), new ScaConst(term.Value, IntType, false), false))
            .ToArray();
        ScalarOp root = comparisons.Length == 1 ? comparisons[0] : new ScaLogical(LogicalBoolOp.And, EquatableList.From(comparisons));
        return (FilteredStatsSelector.Deliver(stats, root, colRefs, options), columns);
    }
}
