using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class LegacyPassedHistogramTests
{
    private static readonly SqlType IntType = new(SqlTypeCategory.Int);

    private static CatalogStatisticsInfo Statistic(string column, double allDensity, IEnumerable<CatalogHistogramStep> steps) => new(
        "ST_" + column,
        false,
        false,
        [column],
        HistogramStepsRaw: [.. steps],
        DensityVectorRaw: [new CatalogDensityVectorEntry([column], allDensity, 4.0)]);

    private static CatalogStatisticsInfo Keys(int values, double rowsPerValue, int first = 0) => Statistic(
        "k",
        1.0 / values,
        Enumerable.Range(first, values).Select(v => new CatalogHistogramStep(v, null, 0.0, rowsPerValue, 0.0, 1.0)));

    private static (EngineStatsState State, ColRefId K, ColRefId Y, RelGet Get) Load(
        ColRefTable colRefs,
        string name,
        long rows,
        CatalogStatisticsInfo key)
    {
        var y = Statistic(
            "y",
            0.001,
            [
                new CatalogHistogramStep(0, null, 0.0, rows / 1000.0, 0.0, 1.0),
                new CatalogHistogramStep(999, null, rows * 0.998, rows / 1000.0, 998.0, rows / 1000.0),
            ]);
        var table = new CatalogTable(
            "dbo",
            name,
            CatalogTableKind.Table,
            [new CatalogColumn("k", IntType, false, false, false, false), new CatalogColumn("y", IntType, false, false, false, false)],
            [],
            "t.sql",
            1,
            Statistics: [key, y],
            RowCount: rows);
        var k = colRefs.AllocateBaseColumn(table, table.Columns[0], name);
        var other = colRefs.AllocateBaseColumn(table, table.Columns[1], name);
        var bindings = EquatableList.Of(new ColumnBinding("k", k), new ColumnBinding("y", other));
        return (
            EngineStatsState.FromTable(table, bindings, colRefs, null, CardinalityModelOptions.Legacy(170)),
            k,
            other,
            new RelGet(table, name, EquatableList.Of(k, other), bindings));
    }

    [Theory]
    [InlineData(JoinKind.LeftSemi)]
    [InlineData(JoinKind.LeftAntiSemi)]
    public void SemiAndAntiJoinsPassTheOtherColumnsFilteredByTheJoinSelectivity(JoinKind kind)
    {
        var colRefs = new ColRefTable();
        var (left, lk, ly, leftGet) = Load(colRefs, "A", 10_000, Keys(100, 100.0));
        var (right, rk, _, rightGet) = Load(colRefs, "B", 2_000, Keys(50, 40.0));
        var join = new RelJoin(leftGet, rightGet, kind, EquatableList.Of(new JoinColPredicate(lk, rk, ComparisonOperator.Equal)));

        var (rows, output) = JoinCeCalculator.EstimateJoin(left, right, join, colRefs, CardinalityModelOptions.Legacy(170));

        Assert.Equal(5_000.0, rows, 3);
        var passed = output.ColumnStats[ly].LegacyPassed;
        Assert.NotNull(passed);
        var steps = passed.Histogram.AggregateSteps();
        Assert.Equal(2, steps.Count);
        Assert.Equal(5.0, steps[0].EqualRows, 6);
        Assert.Equal(4_990.0, steps[1].RangeRows, 6);
        Assert.Equal(5.033832783998669, steps[1].AverageRangeRows, 6);
        Assert.Equal(993.2923639144306, LegacyAggregateHistogram.DistinctCount(passed.Histogram, rows), 4);
    }

    [Fact]
    public void AnInnerJoinReducesDistinctValuesByTheContainedShareButNotByTheLaterRowFilter()
    {
        var colRefs = new ColRefTable();
        var (left, lk, ly, leftGet) = Load(colRefs, "A", 10_000, Keys(100, 100.0));
        var (right, rk, _, rightGet) = Load(colRefs, "B", 2_000, Keys(50, 40.0, 60));
        var join = new RelJoin(leftGet, rightGet, JoinKind.Inner, EquatableList.Of(new JoinColPredicate(lk, rk, ComparisonOperator.Equal)));

        var (rows, output) = JoinCeCalculator.EstimateJoin(left, right, join, colRefs, CardinalityModelOptions.Legacy(170));

        Assert.Equal(160_000.0, rows, 3);
        var passed = output.ColumnStats[ly].LegacyPassed;
        Assert.NotNull(passed);
        var steps = passed.Histogram.AggregateSteps();
        Assert.Equal(2, steps.Count);
        Assert.Equal(160.0, steps[0].EqualRows, 6);
        Assert.Equal(159_680.0, steps[1].RangeRows, 3);
        Assert.Equal(161.0826490879574, steps[1].AverageRangeRows, 6);
        Assert.Equal(993.2923639144306, LegacyAggregateHistogram.DistinctCount(passed.Histogram, rows), 4);
    }

    [Fact]
    public void ARightSemiJoinPassesTheKeptColumnsUnfiltered()
    {
        var colRefs = new ColRefTable();
        var (left, lk, _, leftGet) = Load(colRefs, "B", 2_000, Keys(50, 40.0));
        var (right, rk, ry, rightGet) = Load(colRefs, "A", 10_000, Keys(100, 100.0));
        var join = new RelJoin(leftGet, rightGet, JoinKind.RightSemi, EquatableList.Of(new JoinColPredicate(lk, rk, ComparisonOperator.Equal)));

        var (rows, output) = JoinCeCalculator.EstimateJoin(left, right, join, colRefs, CardinalityModelOptions.Legacy(170));

        Assert.Equal(5_000.0, rows, 3);
        var passed = output.ColumnStats[ry].LegacyPassed;
        Assert.NotNull(passed);
        var steps = passed.Histogram.AggregateSteps();
        Assert.Equal(2, steps.Count);
        Assert.Equal(5.0, steps[0].EqualRows, 6);
        Assert.Equal(4_990.0, steps[1].RangeRows, 6);
        Assert.Equal(10.0, steps[1].AverageRangeRows, 6);
    }

    [Theory]
    [InlineData(true, 0.5, 1.0, 0.5)]
    [InlineData(true, 0.2, 1.0, 0.25)]
    [InlineData(false, 0.5, 0.5, 1.0)]
    public void AColumnLeadingAPairDensityIsReducedInDistinctValuesByTheFilteredColumn(
        bool hasPair,
        double selectivity,
        double expectedPredicate,
        double expectedDistinct)
    {
        var vector = new List<CatalogDensityVectorEntry> { new(["y"], 0.001, 4.0) };
        if (hasPair)
        {
            vector.Add(new CatalogDensityVectorEntry(["y", "k"], 0.00025, 8.0));
        }

        var statistic = new CatalogStatisticsInfo("ST_yk", false, false, hasPair ? ["y", "k"] : ["y"], DensityVectorRaw: vector);
        var table = new CatalogTable(
            "dbo",
            "C",
            CatalogTableKind.Table,
            [new CatalogColumn("k", IntType, false, false, false, false), new CatalogColumn("y", IntType, false, false, false, false)],
            [],
            "t.sql",
            1,
            Statistics: [statistic],
            RowCount: 10_000);
        var colRefs = new ColRefTable();
        var k = colRefs.AllocateBaseColumn(table, table.Columns[0], "c");
        var y = colRefs.AllocateBaseColumn(table, table.Columns[1], "c");
        var bindings = EquatableList.Of(new ColumnBinding("k", k), new ColumnBinding("y", y));
        var state = EngineStatsState.FromTable(table, bindings, colRefs, null, CardinalityModelOptions.Legacy(170));

        var (predicate, distinct) = LegacyMultiColumnDensity.Correlated(state, y, [k], selectivity);

        Assert.Equal(expectedPredicate, predicate, 9);
        Assert.Equal(expectedDistinct, distinct, 9);
    }
}
