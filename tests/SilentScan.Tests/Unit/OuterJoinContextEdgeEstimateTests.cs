using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class OuterJoinContextEdgeEstimateTests
{
    [Fact]
    public void TwoEqualityEdgesOfOneTableUseTheDistinctCountsOfBothColumnSets()
    {
        var left = Table("EdgeA", 1_000, 100, 10, 200);
        var right = Table("EdgeB", 100, 50, 5, 50);
        var colRefs = new ColRefTable();
        var leftK = colRefs.AllocateBaseColumn(left, left.Columns[0], "a");
        var leftJ = colRefs.AllocateBaseColumn(left, left.Columns[1], "a");
        var rightK = colRefs.AllocateBaseColumn(right, right.Columns[0], "b");
        var rightJ = colRefs.AllocateBaseColumn(right, right.Columns[1], "b");
        var leftBindings = EquatableList.Of(new ColumnBinding("k", leftK), new ColumnBinding("j", leftJ));
        var rightBindings = EquatableList.Of(new ColumnBinding("k", rightK), new ColumnBinding("j", rightJ));
        var options = CardinalityModelOptions.New();
        var leftStats = EngineStatsState.FromTable(left, leftBindings, colRefs, null, options);
        var rightStats = EngineStatsState.FromTable(right, rightBindings, colRefs, null, options);
        var predicates = EquatableList.Of(
            new JoinColPredicate(leftK, rightK, ComparisonOperator.Equal),
            new JoinColPredicate(leftJ, rightJ, ComparisonOperator.Equal));
        RelJoin Join(JoinKind kind) => new(
            new RelGet(left, "a", EquatableList.Of(leftK, leftJ), leftBindings),
            new RelGet(right, "b", EquatableList.Of(rightK, rightJ), rightBindings),
            kind,
            predicates);

        var (inner, _) = JoinCeCalculator.EstimateJoin(leftStats, rightStats, Join(JoinKind.Inner), colRefs, options);
        var (outer, _) = JoinCeCalculator.EstimateJoin(leftStats, rightStats, Join(JoinKind.LeftOuter), colRefs, options);

        Assert.InRange(outer - inner, 750.0 * 0.999, 750.0 * 1.001);
    }

    [Fact]
    public void KeysThatMeetNowhereAddNothingToThePreservedRows()
    {
        var left = Table("EdgeO", 10, 10, 10, 10);
        var right = Table("EdgeR", 10, 10, 10, 10, 1_001);
        var colRefs = new ColRefTable();
        var options = CardinalityModelOptions.New();
        var (leftIds, leftBindings) = Columns(colRefs, left, "o");
        var (rightIds, rightBindings) = Columns(colRefs, right, "a");
        var join = new RelJoin(
            new RelGet(left, "o", EquatableList.Of(leftIds.K, leftIds.J), leftBindings),
            new RelGet(right, "a", EquatableList.Of(rightIds.K, rightIds.J), rightBindings),
            JoinKind.LeftOuter,
            EquatableList.Of(new JoinColPredicate(leftIds.K, rightIds.K, ComparisonOperator.Equal)));

        var (rows, _) = JoinCeCalculator.EstimateJoin(
            EngineStatsState.FromTable(left, leftBindings, colRefs, null, options),
            EngineStatsState.FromTable(right, rightBindings, colRefs, null, options),
            join,
            colRefs,
            options);

        Assert.Equal(10.0, rows, 6);
    }

    [Theory]
    [InlineData(100, 100, 10, 1, 6, 500.0)]
    [InlineData(100, 100, 10, 51, 6, 750.0)]
    [InlineData(50, 50, 5, 1, 1, 750.0)]
    public void AnEdgeReachingBothTablesOfTheInnerJoinLeavesOneReducedLeaf(int rows, int keys, int others, int firstKey, int firstOther, double unmatched)
    {
        var a = Table("EdgeA", 1_000, 100, 10, 100);
        var c = Table("EdgeC", 100, 100, 10, 100);
        var d = Table("EdgeD", rows, keys, others, rows, firstKey, firstOther);
        var colRefs = new ColRefTable();
        var options = CardinalityModelOptions.New();
        var (aK, aBindings) = Columns(colRefs, a, "a");
        var (cK, cBindings) = Columns(colRefs, c, "c");
        var (dK, dBindings) = Columns(colRefs, d, "d");
        var inner = new RelJoin(
            new RelGet(a, "a", EquatableList.Of(aK.K, aK.J), aBindings),
            new RelGet(c, "c", EquatableList.Of(cK.K, cK.J), cBindings),
            JoinKind.Inner,
            EquatableList.Of(new JoinColPredicate(aK.K, cK.K, ComparisonOperator.Equal)));
        var (_, joined) = JoinCeCalculator.EstimateJoin(
            EngineStatsState.FromTable(a, aBindings, colRefs, null, options),
            EngineStatsState.FromTable(c, cBindings, colRefs, null, options),
            inner,
            colRefs,
            options);
        var other = EngineStatsState.FromTable(d, dBindings, colRefs, null, options);
        var predicates = EquatableList.Of(
            new JoinColPredicate(aK.K, dK.K, ComparisonOperator.Equal),
            new JoinColPredicate(cK.J, dK.J, ComparisonOperator.Equal));
        RelJoin Join(JoinKind kind) => new(inner, new RelGet(d, "d", EquatableList.Of(dK.K, dK.J), dBindings), kind, predicates);

        var (matched, _) = JoinCeCalculator.EstimateJoin(joined, other, Join(JoinKind.Inner), colRefs, options);
        var (outer, _) = JoinCeCalculator.EstimateJoin(joined, other, Join(JoinKind.LeftOuter), colRefs, options);

        Assert.InRange(outer - matched, unmatched * 0.999, unmatched * 1.001);
    }

    [Fact]
    public void TwoEdgesToOneTableWhileOneEdgeToTheOtherRemainsUseTheContextOfTheThird()
    {
        var a = Table("EdgeA", 1_000, 100, 10, 100);
        var c = Table("EdgeC", 100, 100, 10, 100);
        var d = ThreeColumnTable("EdgeF", 100);
        var colRefs = new ColRefTable();
        var options = CardinalityModelOptions.New();
        var (aK, aBindings) = Columns(colRefs, a, "a");
        var (cK, cBindings) = Columns(colRefs, c, "c");
        var dK = colRefs.AllocateBaseColumn(d, d.Columns[0], "d");
        var dJ = colRefs.AllocateBaseColumn(d, d.Columns[1], "d");
        var dM = colRefs.AllocateBaseColumn(d, d.Columns[2], "d");
        var dBindings = EquatableList.Of(new ColumnBinding("k", dK), new ColumnBinding("j", dJ), new ColumnBinding("m", dM));
        var inner = new RelJoin(
            new RelGet(a, "a", EquatableList.Of(aK.K, aK.J), aBindings),
            new RelGet(c, "c", EquatableList.Of(cK.K, cK.J), cBindings),
            JoinKind.Inner,
            EquatableList.Of(new JoinColPredicate(aK.K, cK.K, ComparisonOperator.Equal)));
        var (_, joined) = JoinCeCalculator.EstimateJoin(
            EngineStatsState.FromTable(a, aBindings, colRefs, null, options),
            EngineStatsState.FromTable(c, cBindings, colRefs, null, options),
            inner,
            colRefs,
            options);
        var other = EngineStatsState.FromTable(d, dBindings, colRefs, null, options);
        var predicates = EquatableList.Of(
            new JoinColPredicate(aK.K, dK, ComparisonOperator.Equal),
            new JoinColPredicate(aK.J, dJ, ComparisonOperator.Equal),
            new JoinColPredicate(cK.J, dM, ComparisonOperator.Equal));
        RelJoin Join(JoinKind kind) => new(inner, new RelGet(d, "d", EquatableList.Of(dK, dJ, dM), dBindings), kind, predicates);

        var (matched, _) = JoinCeCalculator.EstimateJoin(joined, other, Join(JoinKind.Inner), colRefs, options);
        var (outer, _) = JoinCeCalculator.EstimateJoin(joined, other, Join(JoinKind.LeftOuter), colRefs, options);

        Assert.InRange(outer - matched, 499.5, 500.5);
    }

    [Fact]
    public void DistinctPairsOverAnInnerJoinTakeTheJoinColumnAndTheOtherSide()
    {
        var a = Table("EdgeA", 1_000, 100, 10, 100);
        var c = Table("EdgeC", 100, 100, 10, 100);
        var colRefs = new ColRefTable();
        var options = CardinalityModelOptions.New();
        var (aK, aBindings) = Columns(colRefs, a, "a");
        var (cK, cBindings) = Columns(colRefs, c, "c");
        var inner = new RelJoin(
            new RelGet(a, "a", EquatableList.Of(aK.K, aK.J), aBindings),
            new RelGet(c, "c", EquatableList.Of(cK.K, cK.J), cBindings),
            JoinKind.Inner,
            EquatableList.Of(new JoinColPredicate(aK.K, cK.K, ComparisonOperator.Equal)));
        var (_, joined) = JoinCeCalculator.EstimateJoin(
            EngineStatsState.FromTable(a, aBindings, colRefs, null, options),
            EngineStatsState.FromTable(c, cBindings, colRefs, null, options),
            inner,
            colRefs,
            options);

        var (groups, _) = GroupByAndSetOpCeCalculator.EstimateGroupBy(joined, [aK.K, cK.J], false, options);

        Assert.InRange(groups, 99.9, 100.1);
    }

    private static CatalogTable ThreeColumnTable(string name, long rows)
    {
        var type = new SqlType(SqlTypeCategory.Int);
        var pairStatistics = new CatalogStatisticsInfo(
            "ST_kj",
            false,
            false,
            ["k", "j"],
            HistogramStepsRaw: Steps(rows, 100, 1),
            DensityVectorRaw:
            [
                new CatalogDensityVectorEntry(["k"], 0.01, 4.0),
                new CatalogDensityVectorEntry(["k", "j"], 0.01, 8.0),
            ]);
        var secondStatistics = new CatalogStatisticsInfo("ST_j", false, false, ["j"], HistogramStepsRaw: Steps(rows, 10, 1));
        var thirdStatistics = new CatalogStatisticsInfo("ST_m", false, false, ["m"], HistogramStepsRaw: Steps(rows, 10, 6));
        return new CatalogTable(
            "dbo", name, CatalogTableKind.Table,
            [
                new CatalogColumn("k", type, false, false, false, false),
                new CatalogColumn("j", type, false, false, false, false),
                new CatalogColumn("m", type, false, false, false, false),
            ],
            [], "t.sql", 1, Statistics: [pairStatistics, secondStatistics, thirdStatistics], RowCount: rows);
    }

    private static ((ColRefId K, ColRefId J) Ids, EquatableList<ColumnBinding> Bindings) Columns(ColRefTable colRefs, CatalogTable table, string alias)
    {
        var k = colRefs.AllocateBaseColumn(table, table.Columns[0], alias);
        var j = colRefs.AllocateBaseColumn(table, table.Columns[1], alias);
        return ((k, j), EquatableList.Of(new ColumnBinding("k", k), new ColumnBinding("j", j)));
    }

    private static CatalogTable Table(string name, long rows, int keys, int others, int pairs, int firstKey = 1, int firstOther = 1)
    {
        var type = new SqlType(SqlTypeCategory.Int);
        var pairStatistics = new CatalogStatisticsInfo(
            "ST_kj",
            false,
            false,
            ["k", "j"],
            HistogramStepsRaw: Steps(rows, keys, firstKey),
            DensityVectorRaw:
            [
                new CatalogDensityVectorEntry(["k"], 1.0 / keys, 4.0),
                new CatalogDensityVectorEntry(["k", "j"], 1.0 / pairs, 8.0),
            ]);
        var otherStatistics = new CatalogStatisticsInfo("ST_j", false, false, ["j"], HistogramStepsRaw: Steps(rows, others, firstOther));
        return new CatalogTable(
            "dbo", name, CatalogTableKind.Table,
            [new CatalogColumn("k", type, false, false, false, false), new CatalogColumn("j", type, false, false, false, false)],
            [], "t.sql", 1, Statistics: [pairStatistics, otherStatistics], RowCount: rows);
    }

    private static CatalogHistogramStep[] Steps(long rows, int values, int first) =>
        [.. Enumerable.Range(first, values).Select(v => new CatalogHistogramStep((long)v, null, 0.0, (double)rows / values, 0.0, 1.0))];
}
