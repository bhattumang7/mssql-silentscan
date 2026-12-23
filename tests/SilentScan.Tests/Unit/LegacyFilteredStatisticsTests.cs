using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class LegacyFilteredStatisticsTests
{
    private const double Tolerance = 0.01;

    private static readonly SqlType IntType = new(SqlTypeCategory.Int);

    private static readonly CardinalityModelOptions Legacy = CardinalityModelOptions.Legacy(110);

    [Fact]
    public void The_filtered_statistic_supplies_the_row_count_and_the_histogram() =>
        Assert.Equal(200.0, Rows(TableL(), Legacy, Equal("Cat", 0), Equal("K", 3)), Tolerance);

    [Fact]
    public void A_conjunct_without_a_value_range_turns_filtered_statistics_off() =>
        Assert.Equal(16.8, Rows(TableL(), Legacy, Equal("Cat", 0), Equal("K", 3), Compare("Other", ComparisonOperator.LessThan, "M")), Tolerance);

    [Fact]
    public void The_row_count_of_the_filtered_statistic_is_not_scaled_to_the_table() =>
        Assert.Equal(200.0, Rows(TableG(), Legacy, Equal("Cat", 0), Equal("K", 3)), Tolerance);

    [Fact]
    public void A_column_no_predicate_or_grouping_reads_gets_no_filtered_statistic() =>
        Assert.Equal(4000.0, Rows(TableG(), Legacy, Equal("Cat", 0)), Tolerance);

    [Fact]
    public void A_residual_conjunct_on_a_filter_column_is_estimated_within_the_filter() =>
        Assert.Equal(110.0, Rows(TableWiderFilter(), Legacy, Equal("Cat", 0), Equal("K", 3)), Tolerance);

    [Fact]
    public void A_narrower_filter_replaces_a_wider_one() =>
        Assert.Equal(100.0, Rows(TableNestedFilters(), Legacy, Equal("Cat", 0), Equal("Other", 1), Equal("K", 3)), Tolerance);

    [Theory]
    [InlineData(true, 100.0)]
    [InlineData(false, 60.0)]
    public void Unrelated_filters_keep_the_lowest_statistics_id(bool leftFirst, double expected) =>
        Assert.Equal(expected, Rows(TableUnrelated(leftFirst), Legacy, Equal("Left5", 1), Equal("Right5", 1), Equal("M", 3)), Tolerance);

    [Theory]
    [InlineData("D4", ComparisonOperator.Equal, "D7", 1000.0)]
    [InlineData("D4", ComparisonOperator.NotEqual, "D7", 9000.0)]
    [InlineData("D4", ComparisonOperator.LessThan, "D7", 3000.0)]
    [InlineData("D4", ComparisonOperator.GreaterThanOrEqual, "D7", 3000.0)]
    [InlineData("D10", ComparisonOperator.Equal, "D1000", 100.0)]
    [InlineData("U", ComparisonOperator.Equal, "D4", 4.0)]
    [InlineData("N", ComparisonOperator.Equal, "D7", 500.0)]
    [InlineData("N", ComparisonOperator.LessThan, "D7", 1500.0)]
    public void Two_columns_of_one_table_are_guessed_as_the_legacy_estimator_does(string left, ComparisonOperator op, string right, double expected) =>
        Assert.Equal(expected, Rows(TableColumns(), Legacy, Compare(left, op, right)), Tolerance);

    [Theory]
    [InlineData(FilterCombinationStrategy.MinSelectivity, 200.0)]
    [InlineData(FilterCombinationStrategy.Independence, 50.0)]
    public void The_new_estimator_combines_beside_a_filtered_statistic(FilterCombinationStrategy strategy, double expected) =>
        Assert.Equal(expected, Rows(TableL(), CardinalityModelOptions.New(160) with { FilterStrategy = strategy }, Equal("Cat", 0), Equal("K", 3), Equal("Other", 1)), Tolerance);

    [Fact]
    public void Compatibility_120_uses_the_filtered_statistic() =>
        Assert.Equal(200.0, Rows(TableL(), CardinalityModelOptions.New(120), Equal("Cat", 0), Equal("K", 3)), Tolerance);

    [Theory]
    [InlineData(true, JoinKind.Inner, false, 20000.0)]
    [InlineData(true, JoinKind.LeftOuter, false, 20000.0)]
    [InlineData(true, JoinKind.LeftSemi, true, 100.0)]
    [InlineData(false, JoinKind.Inner, false, 20000.0)]
    public void A_join_above_a_filter_reads_the_filtered_histogram(bool legacy, JoinKind kind, bool filteredSideIsInner, double expected)
    {
        var options = legacy ? Legacy : CardinalityModelOptions.New(160);
        var filtered = Table(
            ["Cat", "K"],
            10000,
            Statistic("Cat", null, 10000, Uniform(5, 2000)),
            Statistic("K", null, 10000, Uniform(100, 100)),
            Statistic("K", "([Cat]=(0))", 10000, Uniform(10, 200)));
        var other = Table(
            ["K"],
            190,
            Statistic("K", null, 190, [.. Enumerable.Range(0, 100).Select(value => ((int?)value, value < 10 ? 10.0 : 1.0))])) with
        {
            Name = "B",
        };
        var colRefs = new ColRefTable();
        var cat = colRefs.AllocateBaseColumn(filtered, filtered.Columns[0], "a");
        var key = colRefs.AllocateBaseColumn(filtered, filtered.Columns[1], "a");
        var otherKey = colRefs.AllocateBaseColumn(other, other.Columns[0], "b");
        colRefs.LoadStatistics([key, otherKey]);
        var bindings = EquatableList.Of(new ColumnBinding("Cat", cat), new ColumnBinding("K", key));
        var otherBindings = EquatableList.Of(new ColumnBinding("K", otherKey));
        var left = SingleTableCeCalculator.EstimateSelect(
            EngineStatsState.FromTable(filtered, bindings, colRefs, null, options),
            new ScaComp(ComparisonOperator.Equal, new ScaColRef(cat), new ScaConst(0, IntType, false), false),
            colRefs,
            options).OutputStats;
        var right = EngineStatsState.FromTable(other, otherBindings, colRefs, null, options);
        RelOp leftGet = new RelGet(filtered, "a", EquatableList.Of(cat, key), bindings);
        RelOp rightGet = new RelGet(other, "b", EquatableList.Of(otherKey), otherBindings);
        var join = filteredSideIsInner
            ? new RelJoin(rightGet, leftGet, kind, EquatableList.Of(new JoinColPredicate(otherKey, key, ComparisonOperator.Equal)))
            : new RelJoin(leftGet, rightGet, kind, EquatableList.Of(new JoinColPredicate(key, otherKey, ComparisonOperator.Equal)));

        var (rows, _) = filteredSideIsInner
            ? JoinCeCalculator.EstimateJoin(right, left, join, colRefs, options)
            : JoinCeCalculator.EstimateJoin(left, right, join, colRefs, options);

        Assert.Equal(expected, rows, Tolerance);
    }

    private static Func<IReadOnlyDictionary<string, ColRefId>, ScalarOp> Equal(string column, int value) =>
        columns => new ScaComp(ComparisonOperator.Equal, new ScaColRef(columns[column]), new ScaConst(value, IntType, false), false);

    private static Func<IReadOnlyDictionary<string, ColRefId>, ScalarOp> Compare(string left, ComparisonOperator op, string right) =>
        columns => new ScaComp(op, new ScaColRef(columns[left]), new ScaColRef(columns[right]), false);

    private static double Rows(CatalogTable table, CardinalityModelOptions options, params Func<IReadOnlyDictionary<string, ColRefId>, ScalarOp>[] conjuncts)
    {
        var colRefs = new ColRefTable();
        var columns = table.Columns.ToDictionary(column => column.Name, column => colRefs.AllocateBaseColumn(table, column, "t"));
        var stats = EngineStatsState.FromTable(
            table, [.. table.Columns.Select(column => new ColumnBinding(column.Name, columns[column.Name]))], colRefs, catalog: null, options);
        var built = conjuncts.Select(conjunct => conjunct(columns)).ToArray();
        ScalarOp predicate = built.Length == 1 ? built[0] : new ScaLogical(LogicalBoolOp.And, EquatableList.From(built));
        return SingleTableCeCalculator.EstimateSelect(stats, predicate, colRefs, options).EstimatedRows;
    }

    private static CatalogTable Table(string[] columns, long rows, params CatalogStatisticsInfo[] statistics) =>
        new(
            "dbo", "T", CatalogTableKind.Table,
            [.. columns.Select(name => new CatalogColumn(name, IntType, name == "N", false, false, false))],
            [], "t.sql", 1, RowCount: rows, Statistics: statistics);

    private static CatalogStatisticsInfo Statistic(string column, string? filter, long unfiltered, params (int? Key, double Rows)[] steps)
    {
        var rows = (long)steps.Sum(step => step.Rows);
        return new CatalogStatisticsInfo(
            $"ST_{column}_{filter}", false, false, [column], FilterDefinition: filter,
            Properties: new CatalogStatisticsProperties(rows, rows, steps.Length, unfiltered, 0),
            HistogramStepsRaw: [.. steps.Select(step => new CatalogHistogramStep(step.Key, step.Key?.ToString(System.Globalization.CultureInfo.InvariantCulture), 0.0, step.Rows, 0.0, 1.0))],
            DensityVectorRaw: [new CatalogDensityVectorEntry([column], 1.0 / steps.Length, 4.0)]);
    }

    private static (int? Key, double Rows)[] Uniform(int values, double rows) =>
        [.. Enumerable.Range(0, values).Select(value => ((int?)value, rows))];

    private static CatalogTable TableL() =>
        Table(
            ["Cat", "K", "Other", "M"],
            10000,
            Statistic("Cat", null, 10000, Uniform(5, 2000)),
            Statistic("K", null, 10000, [.. Enumerable.Range(0, 100).Select(value => ((int?)value, value < 10 ? 280.0 : 80.0))]),
            Statistic("Other", null, 10000, Uniform(4, 2500)),
            Statistic("M", null, 10000, [.. Enumerable.Range(0, 7).Select(value => ((int?)value, value < 4 ? 1429.0 : 1428.0))]),
            Statistic("K", "([Cat]=(0))", 10000, Uniform(10, 200)));

    private static CatalogTable TableG() =>
        Table(
            ["Cat", "K"],
            20000,
            Statistic("Cat", null, 20000, Uniform(5, 4000)),
            Statistic("K", "([Cat]=(0))", 10000, Uniform(10, 200)));

    private static CatalogTable TableWiderFilter() =>
        Table(
            ["Cat", "K"],
            10000,
            Statistic("Cat", null, 10000, Uniform(5, 2000)),
            Statistic("K", "([Cat]<(2))", 10000, [.. Enumerable.Range(0, 100).Select(value => ((int?)value, value < 10 ? 220.0 : 20.0))]));

    private static CatalogTable TableNestedFilters() =>
        Table(
            ["Cat", "K", "Other"],
            10000,
            Statistic("Cat", null, 10000, Uniform(5, 2000)),
            Statistic("Other", null, 10000, Uniform(4, 2500)),
            Statistic("K", "([Cat]=(0) AND [Other]=(1))", 10000, [(1, 100), (3, 100), (5, 100), (7, 100), (9, 100)]),
            Statistic("K", "([Cat]=(0))", 10000, Uniform(10, 200)));

    private static CatalogTable TableUnrelated(bool leftFirst)
    {
        var left = Statistic("M", "([Left5]=(1))", 10000, Uniform(4, 500));
        var right = Statistic("M", "([Right5]=(1))", 10000, [.. Enumerable.Range(0, 8).Select(value => ((int?)value, value == 3 ? 300.0 : value == 0 ? 200.0 : 250.0))]);
        return Table(
            ["Left5", "Right5", "M"],
            10000,
            Statistic("Left5", null, 10000, Uniform(5, 2000)),
            Statistic("Right5", null, 10000, Uniform(5, 2000)),
            leftFirst ? left : right,
            leftFirst ? right : left);
    }

    private static CatalogTable TableColumns() =>
        Table(
            ["U", "D1000", "D10", "D4", "D7", "N"],
            10000,
            Statistic("D1000", null, 10000, Uniform(1000, 10)),
            Statistic("D10", null, 10000, Uniform(10, 1000)),
            Statistic("D4", null, 10000, Uniform(4, 2500)),
            Statistic("D7", null, 10000, [.. Enumerable.Range(0, 7).Select(value => ((int?)value, value < 4 ? 1429.0 : 1428.0))]),
            Statistic("N", null, 10000, (null, 5000), (1, 2500), (3, 2500)))
        with
        {
            Indexes = [new CatalogIndex("PK_T", CatalogIndexKind.PrimaryKey, true, ["U"], [], IsClustered: true)],
        };
}
