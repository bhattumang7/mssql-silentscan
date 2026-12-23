using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Optimizer.Migration;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class CardinalityEstimatorUnitTests
{
    private static CatalogTable MakeNoStatsTable(long rows, CatalogTableKind kind = CatalogTableKind.Table) =>
        new(
            SchemaName: "dbo",
            Name: kind == CatalogTableKind.TableVariable ? "@t" : "NoStats",
            Kind: kind,
            Columns:
            [
                new CatalogColumn("A", null, false, false, false, false),
                new CatalogColumn("B", null, false, false, false, false),
                new CatalogColumn("C", null, false, false, false, false),
                new CatalogColumn("D", null, false, false, false, false),
                new CatalogColumn("E", null, false, false, false, false),
            ],
            Indexes: [],
            SourcePath: "dbo.NoStats",
            SourceLine: 0,
            RowCount: rows);

    [Fact]
    public void RowsBeyondTheJoinAreTheUnmatchedRowsOfAPreservedSide()
    {
        var modern = CardinalityModelOptions.New(170);

        Assert.Equal(90_000.0, JoinCeCalculator.RowsBeyondTheJoin(100_000.0, 10_000.0, modern), 6);
        Assert.Equal(40_000.0, JoinCeCalculator.RowsBeyondTheJoin(50_000.0, 10_000.0, modern), 6);
        Assert.Equal(140_000.0, 10_000.0 + JoinCeCalculator.RowsBeyondTheJoin(100_000.0, 10_000.0, modern) + JoinCeCalculator.RowsBeyondTheJoin(50_000.0, 10_000.0, modern), 6);
        Assert.Equal(0.0, JoinCeCalculator.RowsBeyondTheJoin(5_000.0, 10_000.0, modern), 6);
        Assert.Equal(100.0, JoinCeCalculator.RowsBeyondTheJoin(100.0, 0.0, modern), 6);
        Assert.Equal(0.0, JoinCeCalculator.RowsBeyondTheJoin(100.0, 0.0, CardinalityModelOptions.New(150)), 6);
        Assert.Equal(0.0, JoinCeCalculator.RowsBeyondTheJoin(100.0, double.NaN, modern), 6);
    }

    [Theory]
    [InlineData(100_000.0, 2_500.0, 0.25, 99_375.0)]
    [InlineData(10_000.0, 2_500.0, 1.0, 7_500.0)]
    [InlineData(10_000.0, 2_000.0, 0.2, 9_600.0)]
    [InlineData(100_000.0, 2_000.0, 1.0, 98_000.0)]
    [InlineData(0.0, 2_000.0, 0.5, 0.0)]
    public void UnmatchedRowsCombineTheOneSidedConditionWithTheJoinRatio(double side, double joined, double selectivity, double expected)
    {
        Assert.Equal(expected, JoinCeCalculator.UnmatchedRows(side, joined, selectivity, CardinalityModelOptions.New(170)), 6);
    }

    [Theory]
    [InlineData(JoinKind.LeftOuter, ComparisonOperator.Equal, 108_900.08)]
    [InlineData(JoinKind.FullOuter, ComparisonOperator.Equal, 108_900.08)]
    [InlineData(JoinKind.RightOuter, ComparisonOperator.Equal, 10_000.0)]
    public void OuterJoinOnTwoEqualitiesCountsTheUnmatchedPairs(JoinKind kind, ComparisonOperator comparison, double expected)
    {
        var rows = OuterHashShapeRows(kind, comparison);

        Assert.InRange(rows, expected * 0.999, expected * 1.001);
    }

    [Theory]
    [InlineData(JoinKind.LeftOuter, ComparisonOperator.LessThan, 100_000.0)]
    [InlineData(JoinKind.LeftOuter, ComparisonOperator.NotEqual, 100_000.0)]
    [InlineData(JoinKind.RightOuter, ComparisonOperator.LessThan, 10_000.0)]
    [InlineData(JoinKind.RightOuter, ComparisonOperator.NotEqual, 10_000.0)]
    [InlineData(JoinKind.FullOuter, ComparisonOperator.LessThan, 100_000.0)]
    [InlineData(JoinKind.FullOuter, ComparisonOperator.NotEqual, 100_000.0)]
    public void OuterJoinWithANonEqualityConjunctKeepsThePreservedRows(JoinKind kind, ComparisonOperator comparison, double expected)
    {
        Assert.Equal(expected, OuterHashShapeRows(kind, comparison), 4);
    }

    [Theory]
    [InlineData(JoinKind.LeftOuter, 100_809.14)]
    [InlineData(JoinKind.RightOuter, 10_000.0)]
    [InlineData(JoinKind.FullOuter, 104_445.14)]
    public void LegacyOuterJoinOnTwoEqualitiesMatchesEachColumnInTheContextOfTheOthers(JoinKind kind, double expected)
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        static CatalogStatisticsInfo Histogram(string column, IEnumerable<CatalogHistogramStep> steps) =>
            new("ST_" + column, false, false, [column], HistogramStepsRaw: [.. steps]);
        static CatalogStatisticsInfo Frequencies(string column, int values, Func<int, double> rows) =>
            Histogram(column, Enumerable.Range(0, values).Select(v => new CatalogHistogramStep(v, null, 0.0, rows(v), 0.0, 1.0)));
        CatalogTable Table(string name, long rows, CatalogStatisticsInfo key, CatalogStatisticsInfo other) => new(
            "dbo", name, CatalogTableKind.Table,
            [new CatalogColumn("k", intType, false, false, false, false), new CatalogColumn("v", intType, false, false, false, false)],
            [], "t.sql", 1, Statistics: [key, other], RowCount: rows);
        var unique = Histogram("k", [new CatalogHistogramStep(0, null, 0.0, 1.0, 0.0, 1.0), new CatalogHistogramStep(99_999, null, 99_998.0, 1.0, 99_998.0, 1.0)]);
        var tableA = Table("HjA", 100_000, unique, Frequencies("v", 7, v => v is > 0 and < 6 ? 14_286.0 : 14_285.0));
        var tableB = Table("HjB", 10_000, Frequencies("k", 100, _ => 100.0), Frequencies("v", 11, v => v == 0 ? 910.0 : 909.0));
        var colRefs = new ColRefTable();
        var ak = colRefs.AllocateBaseColumn(tableA, tableA.Columns[0], "a");
        var ax = colRefs.AllocateBaseColumn(tableA, tableA.Columns[1], "a");
        var bk = colRefs.AllocateBaseColumn(tableB, tableB.Columns[0], "b");
        var by = colRefs.AllocateBaseColumn(tableB, tableB.Columns[1], "b");
        var bindingsA = EquatableList.Of(new ColumnBinding("k", ak), new ColumnBinding("v", ax));
        var bindingsB = EquatableList.Of(new ColumnBinding("k", bk), new ColumnBinding("v", by));
        var join = new RelJoin(
            new RelGet(tableA, "a", EquatableList.Of(ak, ax), bindingsA),
            new RelGet(tableB, "b", EquatableList.Of(bk, by), bindingsB),
            kind,
            EquatableList.Of(
                new JoinColPredicate(ak, bk, ComparisonOperator.Equal),
                new JoinColPredicate(ax, by, ComparisonOperator.Equal)));
        var options = CardinalityModelOptions.Legacy(170);

        var (rows, _) = JoinCeCalculator.EstimateJoin(
            EngineStatsState.FromTable(tableA, bindingsA, colRefs, null, options),
            EngineStatsState.FromTable(tableB, bindingsB, colRefs, null, options),
            join,
            colRefs,
            options);

        Assert.InRange(rows, expected * 0.995, expected * 1.005);
    }

    [Theory]
    [InlineData(1, null, 109_975.0)]
    [InlineData(null, 1, 109_980.0)]
    [InlineData(1, 1, 109_995.0)]
    public void LegacyFullOuterJoinMatchesEachSideAgainstBothOneSidedConditions(int? leftValue, int? rightValue, double expected)
    {
        var (left, right, colRefs, a, b) = SkewedKeyInputs(CardinalityModelOptions.Legacy(170), 4, 5);
        var intType = new SqlType(SqlTypeCategory.Int);
        var conditions = new List<ScalarOp>();
        if (leftValue is { } l)
        {
            conditions.Add(new ScaComp(ComparisonOperator.Equal, new ScaColRef(a.OutputCols[1]), new ScaConst(l, intType, false)));
        }

        if (rightValue is { } r)
        {
            conditions.Add(new ScaComp(ComparisonOperator.Equal, new ScaColRef(b.OutputCols[1]), new ScaConst(r, intType, false)));
        }

        var residual = conditions.Count == 1 ? conditions[0] : new ScaLogical(LogicalBoolOp.And, EquatableList.Of<ScalarOp>([.. conditions]));
        var join = new RelJoin(a, b, JoinKind.FullOuter, EquatableList.Of(new JoinColPredicate(a.OutputCols[0], b.OutputCols[0], ComparisonOperator.Equal)), residual);

        var (rows, _) = JoinCeCalculator.EstimateJoin(left, right, join, colRefs, CardinalityModelOptions.Legacy(170));

        Assert.InRange(rows, expected * 0.999, expected * 1.001);
    }

    [Theory]
    [InlineData(25_000.0, 10_000.0, 2_500.0)]
    [InlineData(100_000.0, 2_000.0, 2_000.0)]
    public void JoinOnAKeyAndAnInequalityKeepsTheShareOfEachFilteredInput(double leftRows, double rightRows, double expected)
    {
        var options = CardinalityModelOptions.New(170);
        var (left, right, colRefs, a, b) = SkewedKeyInputs(options, 4, 5);
        if (leftRows < left.RowCount)
        {
            left = left.ScaleRowsForFilter(leftRows, null, ColRefSet.From([a.OutputCols[1]]), options);
        }

        if (rightRows < right.RowCount)
        {
            right = right.ScaleRowsForFilter(rightRows, null, ColRefSet.From([b.OutputCols[1]]), options);
        }

        var join = new RelJoin(a, b, JoinKind.Inner, EquatableList.Of(
            new JoinColPredicate(a.OutputCols[0], b.OutputCols[0], ComparisonOperator.Equal),
            new JoinColPredicate(a.OutputCols[1], b.OutputCols[1], ComparisonOperator.LessThan)));

        var (rows, _) = JoinCeCalculator.EstimateJoin(left, right, join, colRefs, options);

        Assert.InRange(rows, expected * 0.995, expected * 1.005);
    }

    private static (EngineStatsState Left, EngineStatsState Right, ColRefTable ColRefs, RelGet A, RelGet B) SkewedKeyInputs(
        CardinalityModelOptions options,
        int leftValues,
        int rightValues)
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        static CatalogStatisticsInfo Histogram(string column, IEnumerable<CatalogHistogramStep> steps) =>
            new("ST_" + column, false, false, [column], HistogramStepsRaw: [.. steps]);
        static CatalogStatisticsInfo Frequencies(string column, int values, double rows) =>
            Histogram(column, Enumerable.Range(0, values).Select(v => new CatalogHistogramStep(v, null, 0.0, rows / values, 0.0, 1.0)));
        CatalogTable Table(string name, long rows, CatalogStatisticsInfo key, CatalogStatisticsInfo other) => new(
            "dbo", name, CatalogTableKind.Table,
            [new CatalogColumn("k", intType, false, false, false, false), new CatalogColumn("v", intType, false, false, false, false)],
            [], "t.sql", 1, Statistics: [key, other], RowCount: rows);
        var unique = Histogram("k", [new CatalogHistogramStep(0, null, 0.0, 1.0, 0.0, 1.0), new CatalogHistogramStep(99_999, null, 99_998.0, 1.0, 99_998.0, 1.0)]);
        var tableA = Table("OsA", 100_000, unique, Frequencies("v", leftValues, 100_000.0));
        var tableB = Table("OsB", 10_000, Frequencies("k", 100, 10_000.0), Frequencies("v", rightValues, 10_000.0));
        var colRefs = new ColRefTable();
        var ak = colRefs.AllocateBaseColumn(tableA, tableA.Columns[0], "a");
        var av = colRefs.AllocateBaseColumn(tableA, tableA.Columns[1], "a");
        var bk = colRefs.AllocateBaseColumn(tableB, tableB.Columns[0], "b");
        var bv = colRefs.AllocateBaseColumn(tableB, tableB.Columns[1], "b");
        var bindingsA = EquatableList.Of(new ColumnBinding("k", ak), new ColumnBinding("v", av));
        var bindingsB = EquatableList.Of(new ColumnBinding("k", bk), new ColumnBinding("v", bv));
        return (
            EngineStatsState.FromTable(tableA, bindingsA, colRefs, null, options),
            EngineStatsState.FromTable(tableB, bindingsB, colRefs, null, options),
            colRefs,
            new RelGet(tableA, "a", EquatableList.Of(ak, av), bindingsA),
            new RelGet(tableB, "b", EquatableList.Of(bk, bv), bindingsB));
    }

    private static double OuterHashShapeRows(JoinKind kind, ComparisonOperator comparison)
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        var table = new CatalogTable(
            "dbo", "Hj", CatalogTableKind.Table,
            [new CatalogColumn("k", intType, false, false, false, false), new CatalogColumn("v", intType, false, false, false, false)],
            [], "t.sql", 1);
        var colRefs = new ColRefTable();
        var ak = colRefs.AllocateBaseColumn(table, table.Columns[0], "a");
        var ax = colRefs.AllocateBaseColumn(table, table.Columns[1], "a");
        var bk = colRefs.AllocateBaseColumn(table, table.Columns[0], "b");
        var by = colRefs.AllocateBaseColumn(table, table.Columns[1], "b");
        EngineStatsState Stats(double rows, ColRefId key, double keys, ColRefId other, double others) => new(
            rows, rows,
            new Dictionary<ColRefId, ColRefStatInfo>
            {
                [key] = new(key, null, "k", null, keys, 0.0, 4.0, false, false),
                [other] = new(other, null, "v", null, others, 0.0, 4.0, false, false),
            },
            [],
            [],
            ConstraintProperty.Empty);
        var join = new RelJoin(
            new RelGet(table, "a", EquatableList.Of(ak, ax), EquatableList.Of(new ColumnBinding("k", ak), new ColumnBinding("v", ax))),
            new RelGet(table, "b", EquatableList.Of(bk, by), EquatableList.Of(new ColumnBinding("k", bk), new ColumnBinding("v", by))),
            kind,
            EquatableList.Of(
                new JoinColPredicate(ak, bk, ComparisonOperator.Equal),
                new JoinColPredicate(ax, by, comparison)));

        var (rows, _) = JoinCeCalculator.EstimateJoin(
            Stats(100_000.0, ak, 100_000.0, ax, 7.0),
            Stats(10_000.0, bk, 100.0, by, 11.0),
            join,
            colRefs,
            CardinalityModelOptions.New(170));

        return rows;
    }

    [Fact]
    public void NoStatsGuesses_MatchLegacyAndNewFormulas()
    {
        var table = MakeNoStatsTable(10000);
        var legacy = CardinalityModelOptions.Legacy(110);
        var @new = CardinalityModelOptions.New(160);

        var eqPred = new ColumnComparisonPredicate("A", ComparisonOperator.Equal, null, IsUnknownVariable: true);
        Assert.InRange(FilterCardinalityEstimator.EstimateRows(table, eqPred, legacy), 999.0, 1001.0);
        Assert.InRange(FilterCardinalityEstimator.EstimateRows(table, eqPred, @new), 99.9, 100.1);

        var table1M = MakeNoStatsTable(1_000_000);
        Assert.InRange(FilterCardinalityEstimator.EstimateRows(table1M, eqPred, legacy), 31620.0, 31625.0);
        Assert.InRange(FilterCardinalityEstimator.EstimateRows(table1M, eqPred, @new), 999.9, 1000.1);

        var btwVar = new ColumnBetweenPredicate("A", null, null, IsUnknownVariable: true);
        Assert.InRange(FilterCardinalityEstimator.EstimateRows(table, btwVar, legacy), 899.0, 901.0);
        Assert.InRange(FilterCardinalityEstimator.EstimateRows(table, btwVar, @new), 1642.0, 1644.0);

        var in2 = new ColumnInListPredicate("A", [1, 2]);
        Assert.InRange(FilterCardinalityEstimator.EstimateRows(table, in2, legacy), 1899.0, 1901.0);
        Assert.InRange(FilterCardinalityEstimator.EstimateRows(table, in2, @new), 149.0, 150.5);

        var in5 = new ColumnInListPredicate("A", [1, 2, 3, 4, 5]);
        Assert.InRange(FilterCardinalityEstimator.EstimateRows(table, in5, legacy), 4094.0, 4096.0);
        Assert.InRange(FilterCardinalityEstimator.EstimateRows(table, in5, @new), 186.0, 187.5);
    }

    [Fact]
    public void CombineAndAndOr_RespectBackoff4TermCapIndependenceAndMinSelectivity()
    {
        var backoff = CardinalityModelOptions.New(160);
        var indep = backoff with { FilterStrategy = FilterCombinationStrategy.Independence };
        var minSel = backoff with { FilterStrategy = FilterCombinationStrategy.MinSelectivity };

        double[] terms = [0.1, 0.2, 0.3, 0.4, 0.5];
        var expectedBackoff = 0.1 * Math.Pow(0.2, 0.5) * Math.Pow(0.3, 0.25) * Math.Pow(0.4, 0.125);
        Assert.Equal(expectedBackoff, FilterCardinalityEstimator.CombineAnd(terms, backoff), 8);
        Assert.Equal(0.1 * 0.2 * 0.3 * 0.4 * 0.5, FilterCardinalityEstimator.CombineAnd(terms, indep), 8);
        Assert.Equal(0.1, FilterCardinalityEstimator.CombineAnd(terms, minSel), 8);

        Assert.Equal(0.5, FilterCardinalityEstimator.CombineOr(terms, minSel), 8);
    }

    [Fact]
    public void ExponentialBackoffBelowTheSmallestNormalDoubleIsZero()
    {
        Assert.Equal(0.0, FilterCardinalityEstimator.CombineAnd([1e-300, 1e-20], CardinalityModelOptions.New(160)));
    }

    [Fact]
    public void FixedRowSources_AndTopClamping_MatchEngineRules()
    {
        var tv = MakeNoStatsTable(5000, CatalogTableKind.TableVariable);
        var below150 = CardinalityModelOptions.New(140);
        var at150 = CardinalityModelOptions.New(150);

        Assert.Equal(1.0, GroupByAndTopCardinalityEstimator.EstimateTableSource(tv, null, below150), 6);
        Assert.Equal(5000.0, GroupByAndTopCardinalityEstimator.EstimateTableSource(tv, null, at150), 6);

        var mstvf = MakeNoStatsTable(1);
        Assert.Equal(1.0, GroupByAndTopCardinalityEstimator.EstimateTableSource(mstvf, TableValuedFunctionKind.MultiStatement, CardinalityModelOptions.Legacy()), 6);
        Assert.Equal(100.0, GroupByAndTopCardinalityEstimator.EstimateTableSource(mstvf, TableValuedFunctionKind.MultiStatement, at150), 6);

        Assert.Equal(15.0, GroupByAndTopCardinalityEstimator.EstimateTop(100.0, new TopSpecification(25, null, 85, false), at150), 6);
        Assert.Equal(100.0, GroupByAndTopCardinalityEstimator.EstimateTop(500.0, new TopSpecification(null, null, 0, true), at150), 6);
    }

    [Fact]
    public void OuterJoinFloors_And_BaseVsSimpleContainment_DifferCorrectly()
    {
        var left = MakeNoStatsTable(1000);
        var right = MakeNoStatsTable(100);
        var preds = new[] { new JoinPredicate("A", "A", ComparisonOperator.Equal) };

        var newBase = CardinalityModelOptions.New(160);
        var newSimple = newBase with { AssumeJoinPredicateDependsOnFilters = true };

        var leftInput = new JoinInput(left, 1000, 100);
        var rightInput = new JoinInput(right, 100, 100);

        var baseEst = JoinCardinalityEstimator.EstimateRows(leftInput, rightInput, preds, JoinKind.Inner, newBase);
        var simpleEst = JoinCardinalityEstimator.EstimateRows(leftInput, rightInput, preds, JoinKind.Inner, newSimple);

        Assert.Equal(100.0 * 100.0 / Math.Sqrt(1000.0), baseEst, 4);
        Assert.Equal(100.0 * 100.0 / Math.Sqrt(100.0), simpleEst, 4);

        var legacyLoj = JoinCardinalityEstimator.EstimateRows(
            new JoinInput(left, 1000, 500),
            new JoinInput(right, 100, 50),
            preds,
            JoinKind.LeftOuter,
            CardinalityModelOptions.Legacy());
        Assert.True(legacyLoj >= 500.0);
    }

    [Fact]
    public void LegacyGuessDamping_NoStatsSemiJoin_FreshOutOfRange_AndSimpleContainment_MatchEngine()
    {
        var bigNoStats = MakeNoStatsTable(1_000_000);
        var twoEq = new AndFilterPredicate(
        [
            new ColumnComparisonPredicate("A", ComparisonOperator.Equal, 1),
            new ColumnComparisonPredicate("B", ComparisonOperator.Equal, 2),
        ]);
        var legacyRows = FilterCardinalityEstimator.EstimateRows(bigNoStats, twoEq, CardinalityModelOptions.Legacy());
        var expectedLegacyRows = 1_000_000.0 * Math.Pow(1_000_000.0, -(0.25 + 0.0625));
        Assert.Equal(expectedLegacyRows, legacyRows, 1);

        var semiRows = JoinCardinalityEstimator.EstimateRows(
            new JoinInput(MakeNoStatsTable(1000), 1000, 1000),
            new JoinInput(MakeNoStatsTable(1000), 1000, 1000),
            [new JoinPredicate("A", "A", ComparisonOperator.Equal)],
            JoinKind.LeftSemi,
            CardinalityModelOptions.New(160));
        Assert.Equal(1000.0, semiRows, 3);

        var staleStat = new CatalogStatisticsInfo(
            "ST_K",
            false,
            false,
            ["K"],
            Properties: new CatalogStatisticsProperties(10000, 10000, 2, 10000, 500),
            HistogramStepsRaw:
            [
                new CatalogHistogramStep(1, "1", 0.0, 100.0, 0.0, 0.0),
                new CatalogHistogramStep(100, "100", 9800.0, 100.0, 98.0, 100.0),
            ],
            DensityVectorRaw: [new CatalogDensityVectorEntry(["K"], 0.01, 4.0)]);
        var staleGtMax = HistogramEvaluator.EvaluateRange(staleStat, ComparisonOperator.GreaterThan, 100, 10000, CardinalityModelOptions.New(160));
        Assert.True(staleGtMax > 0.005);

        var simpleLeft = new CatalogTable(
            "dbo", "L", CatalogTableKind.Table,
            [new CatalogColumn("K", new SqlType(SqlTypeCategory.Int), false, false, false, false)],
            [], "dbo.L", 0, Statistics: [staleStat], RowCount: 10000);
        var simpleRight = new CatalogTable(
            "dbo", "R", CatalogTableKind.Table,
            [new CatalogColumn("K", new SqlType(SqlTypeCategory.Int), false, false, false, false)],
            [], "dbo.R", 0, Statistics: [staleStat], RowCount: 10000);
        var simpleJoinRows = JoinCardinalityEstimator.EstimateRows(
            new JoinInput(simpleLeft, 10000, 1000),
            new JoinInput(simpleRight, 10000, 1000),
            [new JoinPredicate("K", "K", ComparisonOperator.Equal)],
            JoinKind.Inner,
            CardinalityModelOptions.New(160) with { AssumeJoinPredicateDependsOnFilters = true });
        Assert.True(simpleJoinRows < 15000.0);

        var subOneDistinct = GroupByAndTopCardinalityEstimator.ScaleDistinctCountForFilter(100.0, 10.0, 0.5);
        Assert.InRange(subOneDistinct, 0.0, 0.5);
    }

    [Theory]
    [InlineData("SQL_Latin1_General_CP1_CI_AS", true)]
    [InlineData("Latin1_General_CI_AS", false)]
    [InlineData("SQL_Latin1_General_CP1_CS_AS", true)]
    public void StringRangeEstimate_IsAvailableOnlyWhereTheEngineSortOrderIsModelled(string collation, bool available)
    {
        var stat = new CatalogStatisticsInfo(
            "ST_S",
            false,
            false,
            ["S"],
            Properties: new CatalogStatisticsProperties(1000, 1000, 3, 1000, 0),
            HistogramStepsRaw:
            [
                new CatalogHistogramStep("aaaa", "aaaa", 0.0, 10.0, 0.0, 0.0),
                new CatalogHistogramStep("mmmm", "mmmm", 480.0, 10.0, 48.0, 10.0),
                new CatalogHistogramStep("zzzz", "zzzz", 490.0, 10.0, 49.0, 10.0),
            ],
            DensityVectorRaw: [new CatalogDensityVectorEntry(["S"], 0.001, 12.0)]);
        var table = new CatalogTable(
            "dbo", "T", CatalogTableKind.Table,
            [new CatalogColumn("S", new SqlType(SqlTypeCategory.VarChar, Length: 8, Collation: new Collation(collation)), false, false, false, false)],
            [], "dbo.T", 0, Statistics: [stat], RowCount: 1000);
        var predicate = new ColumnBetweenPredicate("S", "bbbb", "cccc");

        var ok = FilterCardinalityEstimator.TryEstimateSelectivity(table, predicate, CardinalityModelOptions.New(160), out var selectivity);
        var rowsOk = FilterCardinalityEstimator.TryEstimateRows(table, predicate, CardinalityModelOptions.New(160), out var rows);

        Assert.Equal(available, ok);
        Assert.Equal(available, rowsOk);
        if (available)
        {
            Assert.InRange(selectivity, 0.0, 1.0);
            Assert.True(rows > 0.0);
        }
    }

    private static CatalogTable StringRangeCallSiteTable()
    {
        var stringStat = new CatalogStatisticsInfo(
            "ST_S",
            false,
            false,
            ["S"],
            Properties: new CatalogStatisticsProperties(1000, 1000, 3, 1000, 0),
            HistogramStepsRaw:
            [
                new CatalogHistogramStep("aaaa", "aaaa", 0.0, 10.0, 0.0, 0.0),
                new CatalogHistogramStep("zzzz", "zzzz", 980.0, 10.0, 98.0, 10.0),
            ],
            DensityVectorRaw: [new CatalogDensityVectorEntry(["S"], 0.001, 12.0)]);
        var intStat = new CatalogStatisticsInfo(
            "ST_K",
            false,
            false,
            ["K"],
            Properties: new CatalogStatisticsProperties(1000, 1000, 3, 1000, 0),
            HistogramStepsRaw:
            [
                new CatalogHistogramStep(1, "1", 0.0, 10.0, 0.0, 0.0),
                new CatalogHistogramStep(100, "100", 980.0, 10.0, 98.0, 10.0),
            ],
            DensityVectorRaw: [new CatalogDensityVectorEntry(["K"], 0.001, 4.0)]);
        return new CatalogTable(
            "dbo", "T", CatalogTableKind.Table,
            [
                new CatalogColumn("K", new SqlType(SqlTypeCategory.Int), false, false, false, false),
                new CatalogColumn("A", new SqlType(SqlTypeCategory.Int), false, false, false, false),
                new CatalogColumn("S", new SqlType(SqlTypeCategory.VarChar, Length: 8, Collation: new Collation("Latin1_General_CS_AS")), false, false, false, false),
            ],
            [], "dbo.T", 0, Statistics: [stringStat, intStat], RowCount: 1000);
    }

    [Fact]
    public void EmpiricalFilteredRows_MultiColumnPathSkipsAStringRangeItCannotEstimate()
    {
        var table = StringRangeCallSiteTable();
        var predicate = new AndFilterPredicate(
        [
            new ColumnComparisonPredicate("K", ComparisonOperator.Equal, 5),
            new ColumnComparisonPredicate("A", ComparisonOperator.Equal, 7),
            new ColumnComparisonPredicate("S", ComparisonOperator.GreaterThan, "bbbb"),
        ]);
        var empirical = new EmpiricalCardinalityContext(
            FilterSelectivityOverrides: new Dictionary<string, double> { [EmpiricalCardinalityContext.FilterKey(table.QualifiedName, ["K", "A"])] = 0.01 });

        var rows = PlanRegressionAnalyzer.ResolveEmpiricalFilteredRows(table, predicate, 77.0, 1000.0, empirical);

        Assert.Equal(77.0, rows);
    }

    [Fact]
    public void EmpiricalFilteredRows_AscendingKeyPathSkipsAStringRangeItCannotEstimate()
    {
        var table = StringRangeCallSiteTable();
        var predicate = new AndFilterPredicate(
        [
            new ColumnComparisonPredicate("K", ComparisonOperator.GreaterThan, 500),
            new ColumnComparisonPredicate("S", ComparisonOperator.GreaterThan, "bbbb"),
        ]);
        var empirical = new EmpiricalCardinalityContext(
            AscendingKeyRowOverrides: new Dictionary<string, double> { [EmpiricalCardinalityContext.AscendingKey(table.QualifiedName, "K")] = 400.0 });

        var rows = PlanRegressionAnalyzer.ResolveEmpiricalFilteredRows(table, predicate, 55.0, 1000.0, empirical);

        Assert.Equal(55.0, rows);
    }

    [Fact]
    public void EmpiricalFilteredRows_AscendingKeyPathStillCombinesEstimableSiblings()
    {
        var table = StringRangeCallSiteTable();
        var predicate = new AndFilterPredicate(
        [
            new ColumnComparisonPredicate("K", ComparisonOperator.GreaterThan, 500),
            new ColumnComparisonPredicate("A", ComparisonOperator.Equal, 7),
        ]);
        var empirical = new EmpiricalCardinalityContext(
            AscendingKeyRowOverrides: new Dictionary<string, double> { [EmpiricalCardinalityContext.AscendingKey(table.QualifiedName, "K")] = 400.0 });

        var rows = PlanRegressionAnalyzer.ResolveEmpiricalFilteredRows(table, predicate, 55.0, 1000.0, empirical);

        Assert.NotEqual(55.0, rows);
        Assert.True(rows >= 1.0);
    }

    [Fact]
    public void FilterEstimator_CaseSensitiveStringEqualityAndRangeAreNotEstimated()
    {
        var table = StringRangeCallSiteTable();
        var options = CardinalityModelOptions.New(160);

        Assert.False(FilterCardinalityEstimator.TryEstimateSelectivity(table, new ColumnComparisonPredicate("S", ComparisonOperator.Equal, "bbbb"), options, out _));
        Assert.False(FilterCardinalityEstimator.TryEstimateSelectivity(table, new ColumnComparisonPredicate("S", ComparisonOperator.LessThan, "bbbb"), options, out _));
        Assert.True(FilterCardinalityEstimator.TryEstimateSelectivity(table, new ColumnComparisonPredicate("K", ComparisonOperator.LessThan, 50), options, out var selectivity));
        Assert.InRange(selectivity, 0.0, 1.0);
    }

    [Fact]
    public void SameColumnOrMerge_MultiColDensityWithExtraPred_HistogramSemiJoin_AndUniqueGroupBy_MatchEngine()
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        var statK = new CatalogStatisticsInfo(
            "ST_K",
            false,
            false,
            ["K"],
            Properties: new CatalogStatisticsProperties(10000, 10000, 2, 10000, 0),
            HistogramStepsRaw:
            [
                new CatalogHistogramStep(1, "1", 0.0, 100.0, 0.0, 0.0),
                new CatalogHistogramStep(100, "100", 9800.0, 100.0, 98.0, 100.0),
            ],
            DensityVectorRaw:
            [
                new CatalogDensityVectorEntry(["K"], 0.01, 4.0),
                new CatalogDensityVectorEntry(["K", "M"], 0.005, 8.0),
            ]);

        var table = new CatalogTable(
            "dbo", "T", CatalogTableKind.Table,
            [
                new CatalogColumn("Id", intType, false, false, false, false),
                new CatalogColumn("K", intType, false, false, false, false),
                new CatalogColumn("M", intType, false, false, false, false),
                new CatalogColumn("R", intType, false, false, false, false),
            ],
            [new CatalogIndex("PK_T", CatalogIndexKind.PrimaryKey, true, ["Id"], [], IsClustered: true)],
            "dbo.T", 0, Statistics: [statK], RowCount: 10000);

        var opts160 = CardinalityModelOptions.New(160);
        var orPred = new OrFilterPredicate(
        [
            new ColumnComparisonPredicate("K", ComparisonOperator.Equal, 1),
            new ColumnComparisonPredicate("K", ComparisonOperator.Equal, 100),
        ]);
        var orRows = FilterCardinalityEstimator.EstimateRows(table, orPred, opts160);
        Assert.Equal(200.0, orRows, 1);

        var andCovered = new AndFilterPredicate(
        [
            new ColumnComparisonPredicate("K", ComparisonOperator.Equal, 1),
            new ColumnComparisonPredicate("M", ComparisonOperator.Equal, 2),
        ]);
        var andCoveredRows = FilterCardinalityEstimator.EstimateRows(table, andCovered, opts160);
        Assert.Equal(50.0, andCoveredRows, 1);

        var andWithExtra = new AndFilterPredicate(
        [
            new ColumnComparisonPredicate("K", ComparisonOperator.Equal, 1),
            new ColumnComparisonPredicate("M", ComparisonOperator.Equal, 2),
            new ColumnComparisonPredicate("R", ComparisonOperator.GreaterThan, 10),
        ]);
        var andRows = FilterCardinalityEstimator.EstimateRows(table, andWithExtra, opts160);
        Assert.InRange(andRows, 6.0, 9.0);

        var disjointStat = new CatalogStatisticsInfo(
            "ST_K2",
            false,
            false,
            ["K"],
            Properties: new CatalogStatisticsProperties(1000, 1000, 2, 1000, 0),
            HistogramStepsRaw:
            [
                new CatalogHistogramStep(500, "500", 0.0, 100.0, 0.0, 0.0),
                new CatalogHistogramStep(600, "600", 800.0, 100.0, 98.0, 8.16),
            ],
            DensityVectorRaw: [new CatalogDensityVectorEntry(["K"], 0.01, 4.0)]);
        var disjointTable = new CatalogTable(
            "dbo", "U", CatalogTableKind.Table,
            [new CatalogColumn("K", intType, false, false, false, false)],
            [], "dbo.U", 0, Statistics: [disjointStat], RowCount: 1000);
        var disjointSemi = JoinCardinalityEstimator.EstimateRows(
            new JoinInput(table, 10000, 10000),
            new JoinInput(disjointTable, 1000, 1000),
            [new JoinPredicate("K", "K", ComparisonOperator.Equal)],
            JoinKind.LeftSemi,
            opts160);
        Assert.Equal(1.0, disjointSemi, 1);

        var uniqueGroupBy = GroupByAndTopCardinalityEstimator.EstimateGroupBy(table, ["Id"], 10000, 2500, opts160);
        Assert.Equal(2500.0, uniqueGroupBy, 1);
    }

    [Fact]
    public void FilteredStats130_IsNotNullNoStats_NotInNulls_Contradictions_AndJoinBoundaryMatch()
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        var catStat = new CatalogStatisticsInfo(
            "ST_Cat",
            false,
            false,
            ["Cat"],
            Properties: new CatalogStatisticsProperties(10000, 10000, 2, 10000, 0),
            HistogramStepsRaw:
            [
                new CatalogHistogramStep(1, "1", 0.0, 1000.0, 0.0, 0.0),
                new CatalogHistogramStep(2, "2", 0.0, 9000.0, 0.0, 0.0),
            ],
            DensityVectorRaw: [new CatalogDensityVectorEntry(["Cat"], 0.5, 2.0)]);
        var subFilteredStat = new CatalogStatisticsInfo(
            "ST_Sub_Cat1",
            false,
            false,
            ["SubCat"],
            FilterDefinition: "([Cat]=(1))",
            Properties: new CatalogStatisticsProperties(1000, 1000, 2, 10000, 0),
            HistogramStepsRaw:
            [
                new CatalogHistogramStep(5, "5", 0.0, 400.0, 0.0, 0.0),
                new CatalogHistogramStep(10, "10", 500.0, 100.0, 4.0, 125.0),
            ],
            DensityVectorRaw: [new CatalogDensityVectorEntry(["SubCat"], 0.2, 5.0)]);
        var nullableStat = new CatalogStatisticsInfo(
            "ST_Tag",
            false,
            false,
            ["Tag"],
            Properties: new CatalogStatisticsProperties(10000, 10000, 3, 10000, 0),
            HistogramStepsRaw:
            [
                new CatalogHistogramStep(null, null, 0.0, 2000.0, 0.0, 0.0),
                new CatalogHistogramStep(1, "1", 0.0, 1000.0, 0.0, 0.0),
                new CatalogHistogramStep(2, "2", 0.0, 7000.0, 0.0, 0.0),
            ],
            DensityVectorRaw: [new CatalogDensityVectorEntry(["Tag"], 0.5, 2.0)]);

        var table = new CatalogTable(
            "dbo", "Filt", CatalogTableKind.Table,
            [
                new CatalogColumn("Id", intType, false, false, false, false),
                new CatalogColumn("Cat", intType, false, false, false, false),
                new CatalogColumn("SubCat", intType, false, false, false, false),
                new CatalogColumn("Tag", intType, true, false, false, false),
                new CatalogColumn("NoStatCol", intType, true, false, false, false),
            ],
            [new CatalogIndex("PK_Filt", CatalogIndexKind.PrimaryKey, true, ["Id"], [], IsClustered: true)],
            "dbo.Filt", 0, Statistics: [catStat, subFilteredStat, nullableStat], RowCount: 10000);

        var opts120 = CardinalityModelOptions.New(120);
        var opts130 = CardinalityModelOptions.New(130);

        var filtPred = new AndFilterPredicate(
        [
            new ColumnComparisonPredicate("Cat", ComparisonOperator.Equal, 1),
            new ColumnComparisonPredicate("SubCat", ComparisonOperator.Equal, 5),
        ]);
        var est130 = FilterCardinalityEstimator.EstimateRows(table, filtPred, opts130);
        var est120 = FilterCardinalityEstimator.EstimateRows(table, filtPred, opts120);
        Assert.Equal(400.0, est130, 1);
        Assert.Equal(400.0, est120, 1);

        var isNotNullNoStats = FilterCardinalityEstimator.EstimateRows(table, new ColumnNullPredicate("NoStatCol", IsNotNull: true), opts130);
        Assert.Equal(9000.0, isNotNullNoStats, 1);

        var notInTag = FilterCardinalityEstimator.EstimateRows(table, new ColumnInListPredicate("Tag", [1], IsNot: true), opts130);
        Assert.Equal(7000.0, notInTag, 1);

        var notInWithNull = FilterCardinalityEstimator.EstimateRows(table, new ColumnInListPredicate("Tag", [1, null], IsNot: true), opts130);
        Assert.Equal(1.0, notInWithNull, 1);

        var contradiction = FilterCardinalityEstimator.EstimateRows(
            table,
            new AndFilterPredicate(
            [
                new ColumnComparisonPredicate("Cat", ComparisonOperator.Equal, 1),
                new ColumnComparisonPredicate("Cat", ComparisonOperator.Equal, 2),
            ]),
            opts130);
        Assert.Equal(1.0, contradiction, 1);

        var subsumed = FilterCardinalityEstimator.EstimateRows(
            table,
            new AndFilterPredicate(
            [
                new ColumnComparisonPredicate("Cat", ComparisonOperator.Equal, 1),
                new ColumnComparisonPredicate("Cat", ComparisonOperator.GreaterThan, 0),
            ]),
            opts130);
        Assert.Equal(1000.0, subsumed, 1);

        var leftBoundaryStat = new CatalogStatisticsInfo(
            "ST_L", false, false, ["K"],
            Properties: new CatalogStatisticsProperties(100, 100, 1, 100, 0),
            HistogramStepsRaw: [new CatalogHistogramStep(50, "50", 0.0, 100.0, 0.0, 0.0)]);
        var rightRangeStat = new CatalogStatisticsInfo(
            "ST_R", false, false, ["K"],
            Properties: new CatalogStatisticsProperties(500, 500, 2, 500, 0),
            HistogramStepsRaw:
            [
                new CatalogHistogramStep(0, "0", 0.0, 0.0, 0.0, 0.0),
                new CatalogHistogramStep(100, "100", 500.0, 0.0, 10.0, 50.0),
            ]);
        var leftTbl = new CatalogTable("dbo", "L", CatalogTableKind.Table, [new CatalogColumn("K", intType, false, false, false, false)], [], "dbo.L", 0, Statistics: [leftBoundaryStat], RowCount: 100);
        var rightTbl = new CatalogTable("dbo", "R", CatalogTableKind.Table, [new CatalogColumn("K", intType, false, false, false, false)], [], "dbo.R", 0, Statistics: [rightRangeStat], RowCount: 500);
        var boundaryJoin = JoinCardinalityEstimator.EstimateRows(
            new JoinInput(leftTbl, 100, 100),
            new JoinInput(rightTbl, 500, 500),
            [new JoinPredicate("K", "K", ComparisonOperator.Equal)],
            JoinKind.Inner,
            opts130);
        Assert.Equal(5000.0, boundaryJoin, 1);
    }

    [Fact]
    public void Batch3_UniqueKeyHotfixOob_NewLikeNoStats_UnknownEqDensity_MultiDensitySubset_AndMstvfPrecedence()
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        var varcharType = new SqlType(SqlTypeCategory.VarChar, Length: 20);
        var stat = new CatalogStatisticsInfo(
            "ST_Id", false, false, ["Id"],
            Properties: new CatalogStatisticsProperties(1000, 1000, 1, 1000, 0),
            HistogramStepsRaw: [new CatalogHistogramStep(1000, "1000", 999.0, 1.0, 999.0, 1.0)]);
        var tagStat = new CatalogStatisticsInfo(
            "ST_Tag", false, false, ["Tag"],
            Properties: new CatalogStatisticsProperties(1000, 1000, 2, 1000, 0),
            HistogramStepsRaw:
            [
                new CatalogHistogramStep(null, null, 0.0, 500.0, 0.0, 0.0),
                new CatalogHistogramStep(10, "10", 450.0, 50.0, 9.0, 50.0),
            ],
            DensityVectorRaw: [new CatalogDensityVectorEntry(["Tag"], 1.0 / 11.0, 50.0)]);
        var tbl = new CatalogTable(
            "dbo", "T", CatalogTableKind.Table,
            [
                new CatalogColumn("Id", intType, false, false, false, false),
                new CatalogColumn("Tag", intType, true, false, false, false),
                new CatalogColumn("Txt", varcharType, true, false, false, false),
            ],
            [new CatalogIndex("PK_T", CatalogIndexKind.PrimaryKey, true, ["Id"], [], IsClustered: true, PageCount: 10)],
            "dbo.T", 0, Statistics: [stat, tagStat], RowCount: 1000);

        var hotfix150 = CardinalityModelOptions.New(150) with { QueryOptimizerHotfixesEnabled = true };
        var oobRows = FilterCardinalityEstimator.EstimateRows(tbl, new ColumnComparisonPredicate("Id", ComparisonOperator.Equal, 9999), hotfix150);
        Assert.Equal(1.0, oobRows, 1);

        var new160 = CardinalityModelOptions.New(160);
        var likeNoStats = FilterCardinalityEstimator.EstimateSelectivity(tbl, new ColumnLikePredicate("Txt", "abc"), new160);
        Assert.Equal(0.09, likeNoStats, 4);

        var unknownEq = FilterCardinalityEstimator.EstimateRows(tbl, new ColumnComparisonPredicate("Tag", ComparisonOperator.Equal, null, IsUnknownVariable: true), new160);
        Assert.Equal(50.0, unknownEq, 1);

        var cat = new DatabaseCatalog { CompatibilityLevel = 160, EnabledGlobalTraceFlags = new HashSet<int> { 9488, 2384, 2386 } };
        var fromOpts = CardinalityModelOptions.From(cat);
        Assert.Equal(10000.0, GroupByAndTopCardinalityEstimator.EstimateTableSource(tbl, TableValuedFunctionKind.MultiStatement, fromOpts), 1);

        Assert.Equal(50.0, GroupByAndTopCardinalityEstimator.EstimateTableSource(tbl, null, new160, builtInTvfName: "REGEXP_MATCHES"), 1);
    }

    [Fact]
    public void Commit3_MultiColDensityMonotonicity_UnknownEqDensityNull_IsDistinctFrom_AndFilteredStatTieBreak()
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        var char5Type = new SqlType(SqlTypeCategory.Char, Length: 5, Collation: new Collation("SQL_Latin1_General_CP1_CI_AS"));
        var statA = new CatalogStatisticsInfo(
            "ST_A", false, false, ["A"],
            Properties: new CatalogStatisticsProperties(1000, 1000, 2, 1000, 0),
            HistogramStepsRaw:
            [
                new CatalogHistogramStep(1, "1", 0.0, 5.0, 0.0, 0.0),
                new CatalogHistogramStep(10, "10", 900.0, 95.0, 8.0, 112.5),
            ],
            DensityVectorRaw:
            [
                new CatalogDensityVectorEntry(["A"], 0.1, 4.0),
                new CatalogDensityVectorEntry(["A", "B"], 0.05, 8.0),
            ]);
        var statB = new CatalogStatisticsInfo(
            "ST_B", false, false, ["B"],
            Properties: new CatalogStatisticsProperties(1000, 1000, 2, 1000, 0),
            HistogramStepsRaw:
            [
                new CatalogHistogramStep(1, "1", 0.0, 500.0, 0.0, 0.0),
                new CatalogHistogramStep(2, "2", 0.0, 500.0, 0.0, 0.0),
            ],
            DensityVectorRaw: [new CatalogDensityVectorEntry(["B"], 0.5, 4.0)]);
        var statNullable = new CatalogStatisticsInfo(
            "ST_N", false, false, ["N"],
            Properties: new CatalogStatisticsProperties(1000, 1000, 2, 1000, 0),
            HistogramStepsRaw:
            [
                new CatalogHistogramStep(null, null, 0.0, 500.0, 0.0, 0.0),
                new CatalogHistogramStep(10, "10", 450.0, 50.0, 9.0, 50.0),
            ],
            DensityVectorRaw: [new CatalogDensityVectorEntry(["N"], 1.0 / 11.0, 4.0)]);
        var filtKeyStat = new CatalogStatisticsInfo(
            "ST_FiltKey", false, false, ["B"],
            FilterDefinition: "([A]=(2))",
            Properties: new CatalogStatisticsProperties(200, 200, 1, 200, 0),
            HistogramStepsRaw: [new CatalogHistogramStep(1, "1", 0.0, 200.0, 0.0, 0.0)]);
        var filtSmallNonKeyStat = new CatalogStatisticsInfo(
            "ST_FiltNonKey", false, false, ["A"],
            FilterDefinition: "([A]=(2))",
            Properties: new CatalogStatisticsProperties(50, 50, 1, 50, 0),
            HistogramStepsRaw: [new CatalogHistogramStep(2, "2", 0.0, 50.0, 0.0, 0.0)]);
        var tbl = new CatalogTable(
            "dbo", "C3T", CatalogTableKind.Table,
            [
                new CatalogColumn("A", intType, false, false, false, false),
                new CatalogColumn("B", intType, false, false, false, false),
                new CatalogColumn("N", intType, true, false, false, false),
                new CatalogColumn("Code", char5Type, false, false, false, false),
            ],
            [], "dbo.C3T", 0,
            Statistics: [statA, statB, statNullable, filtKeyStat, filtSmallNonKeyStat],
            RowCount: 1000);

        var opts160 = CardinalityModelOptions.New(160);
        var opts130 = CardinalityModelOptions.New(130);
        var legacy = CardinalityModelOptions.Legacy(110);

        var selA = FilterCardinalityEstimator.EstimateSelectivity(tbl, new ColumnComparisonPredicate("A", ComparisonOperator.Equal, 1), opts160);
        var selAB = FilterCardinalityEstimator.EstimateSelectivity(
            tbl,
            new AndFilterPredicate(
            [
                new ColumnComparisonPredicate("A", ComparisonOperator.Equal, 1),
                new ColumnComparisonPredicate("B", ComparisonOperator.Equal, 1),
            ]),
            opts160);
        Assert.True(selAB <= selA + 1e-9);

        var unk130 = FilterCardinalityEstimator.EstimateRows(tbl, new ColumnComparisonPredicate("N", ComparisonOperator.Equal, null, IsUnknownVariable: true), opts130);
        var unk160 = FilterCardinalityEstimator.EstimateRows(tbl, new ColumnComparisonPredicate("N", ComparisonOperator.Equal, null, IsUnknownVariable: true), opts160);
        Assert.InRange(unk130, 89.0, 92.0);
        Assert.InRange(unk160, 49.0, 51.0);

        var isNotDistinctNull = FilterCardinalityEstimator.EstimateRows(tbl, new ColumnComparisonPredicate("N", ComparisonOperator.Equal, null, IsDistinctFrom: true), opts160);
        var isDistinctConst = FilterCardinalityEstimator.EstimateRows(tbl, new ColumnComparisonPredicate("N", ComparisonOperator.NotEqual, 10, IsDistinctFrom: true), opts160);
        Assert.Equal(500.0, isNotDistinctNull, 1);
        Assert.Equal(950.0, isDistinctConst, 1);
        Assert.False(FilterPredicateSubsumption.ConjunctSubsumes(
            new ColumnComparisonPredicate("N", ComparisonOperator.NotEqual, 10, IsDistinctFrom: true),
            new ColumnNullPredicate("N", IsNotNull: true),
            tbl));

        var topNullRows = GroupByAndTopCardinalityEstimator.EstimateTop(1000.0, new TopSpecification(null, null, null, false, IsNullTop: true), opts160);
        Assert.Equal(100.0, topNullRows, 1);
        var tiesRows = GroupByAndTopCardinalityEstimator.EstimateTop(1000.0, new TopSpecification(5, null, null, false, true), opts160, orderByDistinctCount: 10.0);
        Assert.Equal(100.0, tiesRows, 1);

        var betweenContradiction = FilterCardinalityEstimator.EstimateSelectivity(tbl, new ColumnBetweenPredicate("Code", "z", "a"), opts160);
        Assert.Equal(0.0, betweenContradiction, 6);

        var legacyLikeTooLong = FilterCardinalityEstimator.EstimateSelectivity(tbl, new ColumnLikePredicate("Code", "abcdef%"), legacy);
        Assert.Equal(0.0, legacyLikeTooLong, 6);

        var hasMatch = HistogramEvaluator.TryFindMatchingFilteredStatistics(
            tbl,
            [
                new ColumnComparisonPredicate("A", ComparisonOperator.Equal, 2),
                new ColumnComparisonPredicate("B", ComparisonOperator.Equal, 1),
            ],
            opts160,
            out var matched,
            out _);
        Assert.True(hasMatch);
        Assert.Equal("ST_FiltKey", matched!.Name);
    }

    [Fact]
    public void Pass3B_MissingStatsJoins_DistinctFromNormalization_Compat170Oor_LikePercent_AndUnknownComparisons()
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        var vcType = new SqlType(SqlTypeCategory.VarChar, Length: 50, Collation: new Collation("SQL_Latin1_General_CP1_CI_AS"));
        var j10Stat = new CatalogStatisticsInfo(
            "ST_K", false, false, ["K"],
            Properties: new CatalogStatisticsProperties(1000, 1000, 1, 1000, 0),
            HistogramStepsRaw: [new CatalogHistogramStep(10, "10", 900.0, 100.0, 9.0, 100.0)],
            DensityVectorRaw: [new CatalogDensityVectorEntry(["K"], 0.1, 4.0)]);
        var j10 = new CatalogTable("dbo", "J10", CatalogTableKind.Table, [new CatalogColumn("K", intType, false, false, false, false)], [], "dbo.J10", 0, Statistics: [j10Stat], RowCount: 1000);
        var jNo = new CatalogTable("dbo", "JNo", CatalogTableKind.Table, [new CatalogColumn("K", intType, false, false, false, false)], [], "dbo.JNo", 0, RowCount: 2000);

        var new160 = CardinalityModelOptions.New(160);
        var new170 = CardinalityModelOptions.New(170);
        var legacy110 = CardinalityModelOptions.Legacy(110);

        var innerNew = JoinCardinalityEstimator.EstimateRows(new JoinInput(j10, 1000, 1000), new JoinInput(jNo, 2000, 2000), [new JoinPredicate("K", "K")], JoinKind.Inner, new160);
        var innerLeg = JoinCardinalityEstimator.EstimateRows(new JoinInput(j10, 1000, 1000), new JoinInput(jNo, 2000, 2000), [new JoinPredicate("K", "K")], JoinKind.Inner, legacy110);
        Assert.InRange(innerNew, 44_000.0, 45_500.0);
        Assert.InRange(innerLeg, 195_000.0, 205_000.0);

        var semiNew = JoinCardinalityEstimator.EstimateRows(new JoinInput(jNo, 2000, 2000), new JoinInput(jNo, 1000, 1000), [new JoinPredicate("K", "K")], JoinKind.LeftSemi, new160);
        Assert.InRange(semiNew, 1_400.0, 1_430.0);

        var nullStat = new CatalogStatisticsInfo(
            "ST_B", false, false, ["B"],
            Properties: new CatalogStatisticsProperties(10000, 10000, 2, 10000, 500),
            HistogramStepsRaw:
            [
                new CatalogHistogramStep(null, null, 0.0, 5000.0, 0.0, 0.0),
                new CatalogHistogramStep(10, "10", 4500.0, 500.0, 9.0, 500.0),
            ],
            DensityVectorRaw: [new CatalogDensityVectorEntry(["B"], 1.0 / 11.0, 4.0)]);
        var txtStat = new CatalogStatisticsInfo(
            "ST_C", false, false, ["C"],
            Properties: new CatalogStatisticsProperties(10000, 10000, 2, 10000, 0),
            HistogramStepsRaw:
            [
                new CatalogHistogramStep(null, null, 0.0, 5000.0, 0.0, 0.0),
                new CatalogHistogramStep("z", "z", 4900.0, 100.0, 49.0, 100.0),
            ]);
        var t = new CatalogTable(
            "dbo", "P3Ce", CatalogTableKind.Table,
            [new CatalogColumn("B", intType, true, false, false, false), new CatalogColumn("C", vcType, true, false, false, false)],
            [], "dbo.P3Ce", 0, Statistics: [nullStat, txtStat], RowCount: 10000);

        var distinctAnd = FilterCardinalityEstimator.EstimateRows(
            t,
            new AndFilterPredicate(
            [
                new ColumnNullPredicate("B", IsNotNull: true),
                new ColumnComparisonPredicate("B", ComparisonOperator.NotEqual, 5, IsDistinctFrom: true),
            ]),
            new160);
        Assert.InRange(distinctAnd, 4_500.0, 5_500.0);

        var distinctOr = FilterCardinalityEstimator.EstimateRows(
            t,
            new OrFilterPredicate(
            [
                new ColumnComparisonPredicate("B", ComparisonOperator.Equal, null, IsDistinctFrom: true),
                new ColumnComparisonPredicate("B", ComparisonOperator.Equal, 10),
            ]),
            new160);
        Assert.InRange(distinctOr, 5_100.0, 5_600.0);

        var likePctNew = FilterCardinalityEstimator.EstimateRows(t, new ColumnLikePredicate("C", "%"), new160);
        var likePctLeg = FilterCardinalityEstimator.EstimateRows(t, new ColumnLikePredicate("C", "%"), legacy110);
        Assert.Equal(5000.0, likePctNew, 1);
        Assert.Equal(5000.0, likePctLeg, 1);

        var neqUnkNew = FilterCardinalityEstimator.EstimateRows(t, new ColumnComparisonPredicate("B", ComparisonOperator.NotEqual, null, IsUnknownVariable: true), new160);
        Assert.Equal(9000.0, neqUnkNew, 1);

        var eqUnkLeg = FilterCardinalityEstimator.EstimateRows(t, new ColumnComparisonPredicate("B", ComparisonOperator.Equal, null, IsUnknownVariable: true), legacy110);
        Assert.InRange(eqUnkLeg, 490.0, 510.0);

        var oor170 = HistogramEvaluator.EvaluateEquality(nullStat, 999, 10500.0, new170) * 10500.0;
        Assert.InRange(oor170, 102.0, 103.0);
    }

    [Fact]
    public void Pass4Ce_MultiColDensity120AndLegacy_NotInVars_OobBounded_NonEquiJoin_LegacyGroupByTopNull_FilteredIn_AndStringInterp()
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        var vcType = new SqlType(SqlTypeCategory.VarChar, 20, Collation: new Collation("SQL_Latin1_General_CP1_CI_AS"));
        var new120 = CardinalityModelOptions.New(120);
        var new130 = CardinalityModelOptions.New(130);
        var new160 = CardinalityModelOptions.New(160);
        var legacy110 = CardinalityModelOptions.Legacy(110);

        var statA = new CatalogStatisticsInfo(
            "ST_AB", false, false, ["A", "B"],
            Properties: new CatalogStatisticsProperties(10_000, 10_000, 2, 10_000, 1_000),
            HistogramStepsRaw:
            [
                new CatalogHistogramStep(1, "1", 0.0, 5000.0, 0.0, 1.0),
                new CatalogHistogramStep(100, "100", 4950.0, 50.0, 98.0, 50.5),
            ],
            DensityVectorRaw:
            [
                new CatalogDensityVectorEntry(["A"], 1.0 / 100.0, 4.0),
                new CatalogDensityVectorEntry(["A", "B"], 1.0 / 100.0, 8.0),
            ]);
        var statB = new CatalogStatisticsInfo(
            "ST_B", false, false, ["B"],
            Properties: new CatalogStatisticsProperties(10_000, 10_000, 2, 10_000, 0),
            HistogramStepsRaw:
            [
                new CatalogHistogramStep(1, "1", 0.0, 5000.0, 0.0, 1.0),
                new CatalogHistogramStep(100, "100", 4950.0, 50.0, 98.0, 50.5),
            ],
            DensityVectorRaw: [new CatalogDensityVectorEntry(["B"], 1.0 / 100.0, 4.0)]);
        var statS = new CatalogStatisticsInfo(
            "ST_S", false, false, ["S"],
            Properties: new CatalogStatisticsProperties(1000, 1000, 2, 1000, 0),
            HistogramStepsRaw:
            [
                new CatalogHistogramStep("0001", "0001", 0.0, 1.0, 0.0, 1.0),
                new CatalogHistogramStep("1000", "1000", 998.0, 1.0, 998.0, 1.0),
            ]);

        var t = new CatalogTable(
            "dbo", "P4Ce", CatalogTableKind.Table,
            [
                new CatalogColumn("A", intType, false, false, false, false),
                new CatalogColumn("B", intType, false, false, false, false),
                new CatalogColumn("NotNullNoStat", intType, false, false, false, false),
                new CatalogColumn("NullNoStat", intType, true, false, false, false),
                new CatalogColumn("S", vcType, false, false, false, false),
            ],
            [], "dbo.P4Ce", 0, Statistics: [statA, statB, statS], RowCount: 10_000);

        var andAB = new AndFilterPredicate([
            new ColumnComparisonPredicate("A", ComparisonOperator.Equal, 1),
            new ColumnComparisonPredicate("B", ComparisonOperator.Equal, 1),
        ]);
        Assert.InRange(FilterCardinalityEstimator.EstimateRows(t, andAB, new120), 3_400.0, 3_650.0);
        Assert.InRange(FilterCardinalityEstimator.EstimateRows(t, andAB, new130), 90.0, 110.0);
        Assert.InRange(FilterCardinalityEstimator.EstimateRows(t, andAB, legacy110), 4_900.0, 5_100.0);

        var notInVars = new ColumnInListPredicate("A", [null, null], IsNot: true, HasUnknownVariables: true);
        Assert.InRange(FilterCardinalityEstimator.EstimateRows(t, notInVars, new160), 8_450.0, 8_600.0);

        var oobTwoSided = HistogramEvaluator.EvaluateInterval(statA, 500, true, 600, true, 11_000.0, new160) * 11_000.0;
        Assert.InRange(oobTwoSided, 85.0, 95.0);

        var t2 = new CatalogTable(
            "dbo", "P4Ce2", CatalogTableKind.Table,
            [new CatalogColumn("A", intType, false, false, false, false)],
            [], "dbo.P4Ce2", 0,
            Statistics:
            [
                new CatalogStatisticsInfo(
                    "ST_A2", false, false, ["A"],
                    Properties: new CatalogStatisticsProperties(5_000, 5_000, 2, 5_000, 0),
                    HistogramStepsRaw:
                    [
                        new CatalogHistogramStep(1, "1", 0.0, 100.0, 0.0, 100.0),
                        new CatalogHistogramStep(50, "50", 4800.0, 100.0, 48.0, 100.0),
                    ])
            ],
            RowCount: 5_000);
        var ltJoin = JoinCardinalityEstimator.EstimateRows(
            new JoinInput(t, 10_000.0, 10_000.0),
            new JoinInput(t2, 5_000.0, 5_000.0),
            [new JoinPredicate("A", "A", ComparisonOperator.LessThan)],
            JoinKind.Inner,
            new160);
        Assert.NotEqual(10_000.0 * 5_000.0 * 0.3, ltJoin);

        var legGbNoStat = GroupByAndTopCardinalityEstimator.EstimateGroupBy(t, ["NotNullNoStat"], 10_000.0, 10_000.0, legacy110);
        Assert.InRange(legGbNoStat, 95.0, 105.0);

        var legTopTies = GroupByAndTopCardinalityEstimator.EstimateTop(10_000.0, new TopSpecification(10, null, null, false, true), legacy110, orderByDistinctCount: 10.0);
        Assert.Equal(10.0, legTopTies, 1);

        var notNullIsNull = FilterCardinalityEstimator.EstimateRows(t, new ColumnNullPredicate("NotNullNoStat", IsNotNull: false), new160);
        Assert.Equal(1.0, notNullIsNull, 1);
        var notNullIsNotNull = FilterCardinalityEstimator.EstimateRows(t, new ColumnNullPredicate("NotNullNoStat", IsNotNull: true), new160);
        Assert.Equal(10_000.0, notNullIsNotNull, 1);

        var distinctNullContra = FilterCardinalityEstimator.EstimateRows(
            t,
            new AndFilterPredicate([
                new ColumnComparisonPredicate("NullNoStat", ComparisonOperator.NotEqual, null, IsDistinctFrom: true),
                new ColumnNullPredicate("NullNoStat", IsNotNull: false),
            ]),
            new160);
        Assert.Equal(1.0, distinctNullContra, 1);

        Assert.True(FilterPredicateSubsumption.ConjunctSubsumes(
            new ColumnComparisonPredicate("A", ComparisonOperator.Equal, 1),
            new ColumnInListPredicate("A", [1, 2]),
            t));

        Assert.Throws<UnmodeledEstimateException>(() => HistogramEvaluator.InterpolateFraction("0040", "0001", "1000"));

        var genSeries = GroupByAndTopCardinalityEstimator.EstimateTableSource(
            t, null, new160, builtInTvfName: "GENERATE_SERIES", generateSeriesConstantRows: 1000.0);
        Assert.Equal(1000.0, genSeries, 1);
    }

    [Fact]
    public void Pass5Ce_MixedJoinUpperBound_RedundantFilter_MultiColSemi_LegacyOrderInvariance_NotInNoStat_Bit_LikeEmpty_AndAvgRangeRows()
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        var bitType = new SqlType(SqlTypeCategory.Bit);
        var vcType = new SqlType(SqlTypeCategory.VarChar, 20, Collation: new Collation("SQL_Latin1_General_CP1_CI_AS"));
        var new160 = CardinalityModelOptions.New(160);
        var legacy110 = CardinalityModelOptions.Legacy(110);

        var statA = new CatalogStatisticsInfo(
            "ST_A", false, false, ["A"],
            Properties: new CatalogStatisticsProperties(10_000, 10_000, 2, 10_000, 0),
            HistogramStepsRaw: [new CatalogHistogramStep(1, "1", 0.0, 100.0, 0.0, 100.0), new CatalogHistogramStep(100, "100", 9800.0, 100.0, 98.0, 100.0)],
            DensityVectorRaw: [new CatalogDensityVectorEntry(["A"], 0.01, 4.0)]);
        var statB = new CatalogStatisticsInfo(
            "ST_B", false, false, ["B"],
            Properties: new CatalogStatisticsProperties(10_000, 10_000, 2, 10_000, 0),
            HistogramStepsRaw: [new CatalogHistogramStep(1, "1", 0.0, 200.0, 0.0, 200.0), new CatalogHistogramStep(50, "50", 9600.0, 200.0, 48.0, 200.0)],
            DensityVectorRaw: [new CatalogDensityVectorEntry(["B"], 0.02, 4.0)]);
        var statS = new CatalogStatisticsInfo(
            "ST_S", false, false, ["S"],
            Properties: new CatalogStatisticsProperties(10_000, 10_000, 2, 10_000, 0),
            HistogramStepsRaw: [new CatalogHistogramStep("aaa", "aaa", 0.0, 5000.0, 0.0, 5000.0), new CatalogHistogramStep("zzz", "zzz", 0.0, 5000.0, 0.0, 5000.0)]);
        var t1 = new CatalogTable(
            "dbo", "P5J1", CatalogTableKind.Table,
            [
                new CatalogColumn("A", intType, false, false, false, false),
                new CatalogColumn("B", intType, false, false, false, false),
                new CatalogColumn("BitNN", bitType, false, false, false, false),
                new CatalogColumn("BitN", bitType, true, false, false, false),
                new CatalogColumn("NoStat", intType, false, false, false, false),
                new CatalogColumn("S", vcType, false, false, false, false),
            ],
            [], "dbo.P5J1", 0, Statistics: [statA, statB, statS], RowCount: 10_000);

        var t2 = new CatalogTable(
            "dbo", "P5J2", CatalogTableKind.Table,
            [new CatalogColumn("A", intType, false, false, false, false), new CatalogColumn("B", intType, false, false, false, false)],
            [], "dbo.P5J2", 0,
            Statistics:
            [
                new CatalogStatisticsInfo("ST_2A", false, false, ["A"], Properties: new CatalogStatisticsProperties(5_000, 5_000, 2, 5_000, 0),
                    HistogramStepsRaw: [new CatalogHistogramStep(1, "1", 0.0, 50.0, 0.0, 50.0), new CatalogHistogramStep(100, "100", 4900.0, 50.0, 98.0, 50.0)],
                    DensityVectorRaw: [new CatalogDensityVectorEntry(["A"], 0.01, 4.0)]),
                new CatalogStatisticsInfo("ST_2B", false, false, ["B"], Properties: new CatalogStatisticsProperties(5_000, 5_000, 2, 5_000, 0),
                    HistogramStepsRaw: [new CatalogHistogramStep(1, "1", 0.0, 100.0, 0.0, 100.0), new CatalogHistogramStep(50, "50", 4800.0, 100.0, 48.0, 100.0)],
                    DensityVectorRaw: [new CatalogDensityVectorEntry(["B"], 0.02, 4.0)]),
            ],
            RowCount: 5_000);

        var mixedNew = JoinCardinalityEstimator.EstimateRows(
            new JoinInput(t1, 10_000.0, 10_000.0),
            new JoinInput(t2, 5_000.0, 5_000.0),
            [new JoinPredicate("A", "A", ComparisonOperator.Equal), new JoinPredicate("B", "B", ComparisonOperator.LessThan)],
            JoinKind.Inner,
            new160);
        Assert.Equal(10_000.0, mixedNew, 1);

        var redundantTwoTable = JoinCardinalityEstimator.EstimateRows(
            new JoinInput(t1, 10_000.0, 4_900.0, new ColumnComparisonPredicate("A", ComparisonOperator.GreaterThan, 50)),
            new JoinInput(t2, 5_000.0, 2_450.0, new ColumnComparisonPredicate("A", ComparisonOperator.GreaterThan, 50)),
            [new JoinPredicate("A", "A", ComparisonOperator.Equal)],
            JoinKind.Inner,
            new160);
        Assert.InRange(redundantTwoTable, 235_000.0, 255_000.0);

        var multiSemi = JoinCardinalityEstimator.EstimateRows(
            new JoinInput(t1, 10_000.0, 10_000.0),
            new JoinInput(t2, 5_000.0, 5_000.0),
            [new JoinPredicate("A", "A", ComparisonOperator.Equal), new JoinPredicate("B", "B", ComparisonOperator.Equal)],
            JoinKind.LeftSemi,
            new160);
        Assert.InRange(multiSemi, 7_000.0, 7_800.0);

        Assert.InRange(FilterCardinalityEstimator.EstimateRows(t1, new ColumnInListPredicate("NoStat", [1, 2, 3], IsNot: true), new160), 5_900.0, 5_980.0);
        Assert.InRange(FilterCardinalityEstimator.EstimateRows(t1, new ColumnInListPredicate("NoStat", [1, 2, 3], IsNot: true), legacy110), 480.0, 495.0);

        Assert.Equal(5_000.0, FilterCardinalityEstimator.EstimateRows(t1, new ColumnComparisonPredicate("BitNN", ComparisonOperator.Equal, 1), legacy110), 1);
        Assert.Equal(3_300.0, FilterCardinalityEstimator.EstimateRows(t1, new ColumnComparisonPredicate("BitN", ComparisonOperator.Equal, 1), legacy110), 1);

        Assert.Equal(1.0, FilterCardinalityEstimator.EstimateRows(t1, new ColumnLikePredicate("S", ""), new160), 1);

        var mixedGb = GroupByAndTopCardinalityEstimator.EstimateGroupBy(t1, ["A", "NoStat"], 10_000.0, 10_000.0, legacy110);
        Assert.InRange(mixedGb, 900.0, 1_150.0);
    }

    [Fact]
    public void Pass6Ce_BaseContainmentSemiScaling_LegacyMultiColEquijoin_CiStringKeys_AndSubsumptionGuards()
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        var vcType = new SqlType(SqlTypeCategory.VarChar, 20, Collation: new Collation("SQL_Latin1_General_CP1_CI_AS"));
        var new170 = CardinalityModelOptions.New(170);
        var legacy110 = CardinalityModelOptions.Legacy(110);

        var t1 = new CatalogTable(
            "dbo", "P6T1", CatalogTableKind.Table,
            [new CatalogColumn("A", intType, false, false, false, false), new CatalogColumn("B", intType, false, false, false, false), new CatalogColumn("S", vcType, false, false, false, false)],
            [], "dbo.P6T1", 0,
            Statistics:
            [
                new CatalogStatisticsInfo("ST_1A", false, false, ["A"], Properties: new CatalogStatisticsProperties(1000, 1000, 2, 1000, 0),
                    HistogramStepsRaw: [new CatalogHistogramStep(1, "1", 0.0, 10.0, 0.0, 10.0), new CatalogHistogramStep(100, "100", 980.0, 10.0, 98.0, 10.0)],
                    DensityVectorRaw: [new CatalogDensityVectorEntry(["A"], 0.01, 4.0)]),
                new CatalogStatisticsInfo("ST_1B", false, false, ["B"], Properties: new CatalogStatisticsProperties(1000, 1000, 2, 1000, 0),
                    HistogramStepsRaw: [new CatalogHistogramStep(1, "1", 0.0, 20.0, 0.0, 20.0), new CatalogHistogramStep(50, "50", 960.0, 20.0, 48.0, 20.0)],
                    DensityVectorRaw: [new CatalogDensityVectorEntry(["B"], 0.02, 4.0)]),
                new CatalogStatisticsInfo("ST_1S", false, false, ["S"], Properties: new CatalogStatisticsProperties(1000, 1000, 2, 1000, 0),
                    HistogramStepsRaw: [new CatalogHistogramStep("apple", "apple", 0.0, 200.0, 0.0, 200.0), new CatalogHistogramStep("zebra", "zebra", 0.0, 800.0, 0.0, 800.0)]),
            ],
            RowCount: 1000);
        var t2 = new CatalogTable(
            "dbo", "P6T2", CatalogTableKind.Table,
            [new CatalogColumn("A", intType, false, false, false, false), new CatalogColumn("B", intType, false, false, false, false)],
            [], "dbo.P6T2", 0,
            Statistics:
            [
                new CatalogStatisticsInfo("ST_2A", false, false, ["A"], Properties: new CatalogStatisticsProperties(500, 500, 2, 500, 0),
                    HistogramStepsRaw: [new CatalogHistogramStep(1, "1", 0.0, 5.0, 0.0, 5.0), new CatalogHistogramStep(100, "100", 490.0, 5.0, 98.0, 5.0)],
                    DensityVectorRaw: [new CatalogDensityVectorEntry(["A"], 0.01, 4.0)]),
                new CatalogStatisticsInfo("ST_2B", false, false, ["B"], Properties: new CatalogStatisticsProperties(500, 500, 2, 500, 0),
                    HistogramStepsRaw: [new CatalogHistogramStep(1, "1", 0.0, 10.0, 0.0, 10.0), new CatalogHistogramStep(50, "50", 480.0, 10.0, 48.0, 10.0)],
                    DensityVectorRaw: [new CatalogDensityVectorEntry(["B"], 0.02, 4.0)]),
            ],
            RowCount: 500);

        var existsFiltered = JoinCardinalityEstimator.EstimateRows(
            new JoinInput(t1, 1000.0, 1000.0),
            new JoinInput(t2, 500.0, 10.0),
            [new JoinPredicate("A", "A", ComparisonOperator.Equal)],
            JoinKind.LeftSemi,
            new170);
        Assert.InRange(existsFiltered, 90.0, 105.0);

        var notExistsFiltered = JoinCardinalityEstimator.EstimateRows(
            new JoinInput(t1, 1000.0, 1000.0),
            new JoinInput(t2, 500.0, 10.0),
            [new JoinPredicate("A", "A", ComparisonOperator.Equal)],
            JoinKind.LeftAntiSemi,
            new170);
        Assert.InRange(notExistsFiltered, 895.0, 910.0);

        var legMulti = JoinCardinalityEstimator.EstimateRows(
            new JoinInput(t1, 1000.0, 1000.0),
            new JoinInput(t2, 500.0, 500.0),
            [new JoinPredicate("A", "A", ComparisonOperator.Equal), new JoinPredicate("B", "B", ComparisonOperator.Equal)],
            JoinKind.Inner,
            legacy110);
        Assert.InRange(legMulti, 95.0, 105.0);

        Assert.Equal(200.0, FilterCardinalityEstimator.EstimateRows(t1, new ColumnComparisonPredicate("S", ComparisonOperator.Equal, "APPLE"), new170), 1);

        Assert.False(FilterPredicateSubsumption.ConjunctSubsumes(
            new ColumnInListPredicate("A", [10], IsNot: true),
            new ColumnComparisonPredicate("A", ComparisonOperator.GreaterThan, 5),
            t1));
        Assert.False(FilterPredicateSubsumption.ConjunctSubsumes(
            new ColumnComparisonPredicate("A", ComparisonOperator.NotEqual, 5, IsDistinctFrom: true),
            new ColumnComparisonPredicate("A", ComparisonOperator.NotEqual, 5),
            t1));
    }

    [Fact]
    public void Pass7Ce_CoarseInteriorEqualRows_LegacyDistinctScaling_DiscreteIntIntervals_OrRangeMerge_AndNotEqualMerge()
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        var eqSteps = Enumerable.Range(1, 50)
            .Select(i => new CatalogHistogramStep(i, i.ToString(System.Globalization.CultureInfo.InvariantCulture), 0.0, 200.0, 0.0, 0.0))
            .ToList();
        var eqStat = new CatalogStatisticsInfo(
            "ST_K", false, false, ["K"],
            Properties: new CatalogStatisticsProperties(10000, 10000, 50, 10000, 0),
            HistogramStepsRaw: eqSteps,
            DensityVectorRaw: [new CatalogDensityVectorEntry(["K"], 0.02, 4.0)]);
        var multiStat = new CatalogStatisticsInfo(
            "ST_KV", false, false, ["K", "V"],
            Properties: new CatalogStatisticsProperties(10000, 10000, 50, 10000, 0),
            HistogramStepsRaw: eqSteps,
            DensityVectorRaw:
            [
                new CatalogDensityVectorEntry(["K"], 0.02, 4.0),
                new CatalogDensityVectorEntry(["K", "V"], 0.01, 8.0),
            ]);
        var t = new CatalogTable(
            "dbo", "T", CatalogTableKind.Table,
            [
                new CatalogColumn("K", intType, false, false, false, false),
                new CatalogColumn("V", intType, false, false, false, false),
            ],
            [], "dbo.T", 0, Statistics: [eqStat, multiStat], RowCount: 10000);

        var new170 = CardinalityModelOptions.New(170);
        var legacy110 = CardinalityModelOptions.Legacy(110);

        var coarseEqJoin = JoinCardinalityEstimator.EstimateRows(
            new JoinInput(t, 10000.0, 10000.0),
            new JoinInput(t, 10000.0, 10000.0),
            [new JoinPredicate("K", "K", ComparisonOperator.Equal)],
            JoinKind.Inner,
            new170);
        Assert.InRange(coarseEqJoin, 1_990_000.0, 2_010_000.0);

        var legGbFiltered = GroupByAndTopCardinalityEstimator.EstimateGroupBy(t, ["K"], 10000.0, 100.0, legacy110);
        Assert.Equal(43.4, legGbFiltered, 1);

        var legMultiJoin = JoinCardinalityEstimator.EstimateRows(
            new JoinInput(t, 10000.0, 10000.0),
            new JoinInput(t, 10000.0, 10000.0),
            [new JoinPredicate("K", "K", ComparisonOperator.Equal), new JoinPredicate("V", "V", ComparisonOperator.Equal)],
            JoinKind.Inner,
            legacy110);
        Assert.InRange(legMultiJoin, 990_000.0, 1_010_000.0);

        var discreteStat = new CatalogStatisticsInfo(
            "ST_X", false, false, ["K"],
            Properties: new CatalogStatisticsProperties(1000, 1000, 2, 1000, 0),
            HistogramStepsRaw:
            [
                new CatalogHistogramStep(1, "1", 0.0, 100.0, 0.0, 0.0),
                new CatalogHistogramStep(4, "4", 200.0, 700.0, 2.0, 100.0),
            ],
            DensityVectorRaw: [new CatalogDensityVectorEntry(["K"], 0.25, 4.0)]);
        var td = t with { Statistics = [discreteStat], RowCount = 1000 };
        Assert.Equal(100.0, FilterCardinalityEstimator.EstimateRows(td, new ColumnBetweenPredicate("K", 3, 3), new170), 1);
        Assert.Equal(1.0, FilterCardinalityEstimator.EstimateRows(td, new ColumnBetweenPredicate("K", 2, 3, LowInclusive: false, HighInclusive: false), new170), 1);

        var orRange = new OrFilterPredicate(
        [
            new ColumnComparisonPredicate("K", ComparisonOperator.LessThan, 10),
            new ColumnComparisonPredicate("K", ComparisonOperator.GreaterThan, 40),
        ]);
        Assert.InRange(FilterCardinalityEstimator.EstimateRows(t, orRange, new170), 3750.0, 3850.0);

        var neqAnd = new AndFilterPredicate(
        [
            new ColumnComparisonPredicate("K", ComparisonOperator.NotEqual, 5),
            new ColumnComparisonPredicate("K", ComparisonOperator.NotEqual, 6),
        ]);
        Assert.Equal(9600.0, FilterCardinalityEstimator.EstimateRows(t, neqAnd, new170), 1);
    }

    [Fact]
    public void HistogramInterpolate_EqualBoundsAndTimeSpan_AndGroupBySetOpAlignment()
    {
        Assert.Equal(1.0, HistogramEvaluator.InterpolateFraction(10, 10, 10));
        Assert.Equal(0.0, HistogramEvaluator.InterpolateFraction(5, 10, 10));
        Assert.Equal(0.25, HistogramEvaluator.InterpolateFraction(TimeSpan.FromHours(3), TimeSpan.FromHours(0), TimeSpan.FromHours(12)), 4);

        var opts = CardinalityModelOptions.New(160);
        var c1 = new ColRefId(0);
        var c2 = new ColRefId(1);
        var stats = new EngineStatsState(
            rowCount: 10_000.0,
            baseRowCount: 10_000.0,
            columnStats: new Dictionary<ColRefId, ColRefStatInfo>
            {
                [c1] = new(c1, null, "A", null, 100.0, 0.0, 4.0, false, false),
                [c2] = new(c2, null, "B", null, 50.0, 0.0, 4.0, false, false),
            },
            multiColDensities: [],
            filteredStats: [],
            constraints: ConstraintProperty.Empty);

        var (gbRows, _) = GroupByAndSetOpCeCalculator.EstimateGroupBy(stats, [c1, c2], hasGroupingSets: false, opts);
        var expectedGb = GroupByAndTopCardinalityEstimator.CombineDistinctCounts(10_000.0, [100.0, 50.0], opts);
        Assert.Equal(expectedGb, gbRows, 6);

        var top = new RelTop(new RelConstTableGet(10_000, EquatableList<ColRefId>.Empty), ConstantCount: 10, Percent: null, Offset: null, IsVariable: false, WithTies: true);
        var (topRows, _) = GroupByAndSetOpCeCalculator.EstimateTop(stats, top, opts);
        var expectedTop = GroupByAndTopCardinalityEstimator.EstimateTop(10_000.0, new TopSpecification(10, null, null, false, true), opts);
        Assert.Equal(expectedTop, topRows, 6);

        var scaled = stats.ScaleRows(1_000.0);
        var expectedDistinct = GroupByAndTopCardinalityEstimator.ScaleDistinctCountForFilter(10_000.0, 100.0, 1_000.0, opts.Estimator);
        Assert.Equal(expectedDistinct, scaled.ColumnStats[c1].DistinctCount, 4);

        var leftUnion = new EngineStatsState(9_000.0, 9_000.0,
            new Dictionary<ColRefId, ColRefStatInfo> { [c1] = new(c1, null, "A", null, 100.0, 0.0, 4.0, false, false) },
            [], [], ConstraintProperty.Empty);
        var rightUnion = new EngineStatsState(1_000.0, 1_000.0,
            new Dictionary<ColRefId, ColRefStatInfo> { [c2] = new(c2, null, "A", null, 50.0, 1.0, 4.0, false, false) },
            [], [], ConstraintProperty.Empty);
        var cOut = new ColRefId(2);
        var (_, unionStats) = GroupByAndSetOpCeCalculator.EstimateUnionAll(leftUnion, rightUnion, [new UnionColumnMap(cOut, c1, c2)], opts);
        Assert.Equal(0.1, unionStats.ColumnStats[cOut].NullFraction, 4);

        var ascStat = new CatalogStatisticsInfo(
            "ST_Asc", true, false, ["K"],
            Properties: new CatalogStatisticsProperties(1000, 1000, 2, 1000, 500),
            HistogramStepsRaw:
            [
                new CatalogHistogramStep(10, "10", 0.0, 100.0, 0.0, 1.0),
                new CatalogHistogramStep(100, "100", 800.0, 100.0, 89.0, 10.0),
            ],
            DensityVectorRaw: [new CatalogDensityVectorEntry(["K"], 0.01, 4.0)]);
        Assert.Equal(1000.0 / 82.0 / 1500.0, HistogramEvaluator.EvaluateEquality(ascStat, 5, 1500.0, opts), 6);
        Assert.True(HistogramEvaluator.EvaluateEquality(ascStat, 150, 1500.0, opts) > 0.0);
    }

    [Fact]
    public void EngineStatsAndSingleTableCe_HandleNullStepNullFractionNotInNullEmptyLikeAndMultiColScaling()
    {
        var opts = CardinalityModelOptions.New(160);
        var intType = new SqlType(SqlTypeCategory.Int);
        var strType = new SqlType(SqlTypeCategory.VarChar, Length: 20);
        var statA = new CatalogStatisticsInfo(
            "ST_A", false, false, ["A"],
            Properties: new CatalogStatisticsProperties(1000, 1000, 3, 1000, 800),
            HistogramStepsRaw:
            [
                new CatalogHistogramStep(null, null, 0.0, 200.0, 0.0, 1.0),
                new CatalogHistogramStep(1, "1", 0.0, 400.0, 0.0, 1.0),
                new CatalogHistogramStep(10, "10", 390.0, 10.0, 39.0, 0.0),
            ],
            DensityVectorRaw: [new CatalogDensityVectorEntry(["A"], 0.1, 4.0)]);
        var table = new CatalogTable(
            "dbo", "T", CatalogTableKind.Table,
            [
                new CatalogColumn("A", intType, true, false, false, false),
                new CatalogColumn("B", intType, true, false, false, false),
                new CatalogColumn("S", strType, true, false, false, false),
            ],
            [], "ce.sql", 1, RowCount: 1000, Statistics: [statA]);

        var colRefs = new ColRefTable();
        var aRef = colRefs.AllocateBaseColumn(table, table.Columns[0], "t");
        var bRef = colRefs.AllocateBaseColumn(table, table.Columns[1], "t");
        var sRef = colRefs.AllocateBaseColumn(table, table.Columns[2], "t");
        var bindings = EquatableList.Of(new ColumnBinding("A", aRef), new ColumnBinding("B", bRef), new ColumnBinding("S", sRef));
        var stats = EngineStatsState.FromTable(table, bindings, colRefs, catalog: null, opts);

        Assert.Equal(0.2, stats.ColumnStats[aRef].NullFraction, 4);

        var avgFallback = HistogramEvaluator.EvaluateEquality(statA, 5, 1000.0, opts);
        Assert.Equal(10.0 / 1000.0, avgFallback, 6);

        var notInNull = new ScaInList(new ScaColRef(aRef),
            EquatableList.Of<ScalarOp>(
                new ScaConst(1, intType, false),
                new ScaConst(null, intType, true)),
            IsNot: true);
        Assert.Equal(0.0, SingleTableCeCalculator.EstimateSelectivity(stats, notInNull, colRefs, opts), 6);

        var dupIn = new ScaInList(new ScaColRef(aRef),
            EquatableList.Of<ScalarOp>(
                new ScaConst(1, intType, false),
                new ScaConst(1, intType, false)),
            IsNot: false);
        var singleIn = new ScaInList(new ScaColRef(aRef),
            EquatableList.Of<ScalarOp>(new ScaConst(1, intType, false)),
            IsNot: false);
        Assert.Equal(
            SingleTableCeCalculator.EstimateSelectivity(stats, singleIn, colRefs, opts),
            SingleTableCeCalculator.EstimateSelectivity(stats, dupIn, colRefs, opts),
            6);

        var nonConstBetween = new ScaBetween(
            new ScaColRef(aRef),
            new ScaParam("@lo", intType),
            new ScaParam("@hi", intType),
            IsNot: false);
        var expectedBetween = FilterCardinalityEstimator.CombineAnd(
            [CardinalityConstants.SelectivityGreaterThan, CardinalityConstants.SelectivityGreaterThan], opts);
        Assert.Equal(expectedBetween, SingleTableCeCalculator.EstimateSelectivity(stats, nonConstBetween, colRefs, opts), 6);

        var likeEmpty = new ScaLike(new ScaColRef(sRef), new ScaConst(string.Empty, strType, false), IsNot: false);
        Assert.True(SingleTableCeCalculator.EstimateSelectivity(stats, likeEmpty, colRefs, opts) > 0.0);

        var multiColStats = new EngineStatsState(
            100.0, 10_000.0,
            new Dictionary<ColRefId, ColRefStatInfo>
            {
                [aRef] = new(aRef, null, "A", null, 100.0, 0.0, 4.0, false, false),
                [bRef] = new(bRef, null, "B", null, 100.0, 0.0, 4.0, false, false),
            },
            [new MultiColDensity(EquatableList.Of(aRef, bRef), 0.001, 8.0)],
            [],
            ConstraintProperty.Empty);
        var gbResult = GroupByAndSetOpCeCalculator.EstimateGroupBy(multiColStats, [aRef, bRef], false, opts);
        var expectedScaled = GroupByAndTopCardinalityEstimator.ScaleDistinctCountForFilter(10_000.0, 1000.0, 100.0, opts.Estimator);
        Assert.Equal(Math.Min(100.0, expectedScaled), gbResult.EstimatedRows, 4);
    }

    [Fact]
    public void EstimateTop_NullOffsetAtCompat160_TreatsOffsetAsZeroInsteadOfZeroingRows()
    {
        var opts160 = CardinalityModelOptions.New(160);
        var rows = GroupByAndTopCardinalityEstimator.EstimateTop(
            childRows: 1000.0,
            new TopSpecification(10, null, null, false, IsNullOffset: true),
            options: opts160);

        Assert.Equal(10.0, rows, 6);
    }

    [Fact]
    public void SingleTableCeCalculator_NotNullRejectingPredicateAndLikeWildcardAndFilteredSingleColGroupBy_MatchEngine()
    {
        var opts = CardinalityModelOptions.New(160);
        var intType = new SqlType(SqlTypeCategory.Int);
        var strType = new SqlType(SqlTypeCategory.VarChar, Length: 20);
        var histA = new CatalogStatisticsInfo(
            "ST_A", false, false, ["A"],
            Properties: new CatalogStatisticsProperties(1000, 1000, 2, 1000, 800),
            HistogramStepsRaw:
            [
                new CatalogHistogramStep(null, null, 0.0, 200.0, 0.0, 1.0),
                new CatalogHistogramStep(10, "10", 500.0, 300.0, 10.0, 50.0),
            ],
            DensityVectorRaw: [new CatalogDensityVectorEntry(["A"], 0.01, 4.0)]);
        var histS = new CatalogStatisticsInfo(
            "ST_S", false, false, ["S"],
            Properties: new CatalogStatisticsProperties(1000, 1000, 2, 1000, 800),
            HistogramStepsRaw:
            [
                new CatalogHistogramStep(null, null, 0.0, 200.0, 0.0, 1.0),
                new CatalogHistogramStep("abd", "abd", 700.0, 100.0, 10.0, 70.0),
            ],
            DensityVectorRaw: [new CatalogDensityVectorEntry(["S"], 0.1, 20.0)]);
        var table = new CatalogTable(
            "dbo", "T", CatalogTableKind.Table,
            [
                new CatalogColumn("A", intType, true, false, false, false),
                new CatalogColumn("B", intType, true, false, false, false),
                new CatalogColumn("S", strType, true, false, false, false),
            ],
            [], "ce.sql", 1, RowCount: 1000, Statistics: [histA, histS]);

        var colRefs = new ColRefTable();
        var aRef = colRefs.AllocateBaseColumn(table, table.Columns[0], "t");
        var bRef = colRefs.AllocateBaseColumn(table, table.Columns[1], "t");
        var sRef = colRefs.AllocateBaseColumn(table, table.Columns[2], "t");
        var bindings = EquatableList.Of(new ColumnBinding("A", aRef), new ColumnBinding("B", bRef), new ColumnBinding("S", sRef));
        var stats = EngineStatsState.FromTable(table, bindings, colRefs, catalog: null, opts);

        var notEq = new ScaLogical(
            LogicalBoolOp.Not,
            EquatableList.Of<ScalarOp>(new ScaComp(ComparisonOperator.Equal, new ScaColRef(aRef), new ScaConst(10, intType, false), false)));
        var eqSel = SingleTableCeCalculator.EstimateSelectivity(stats, new ScaComp(ComparisonOperator.Equal, new ScaColRef(aRef), new ScaConst(10, intType, false), false), colRefs, opts);
        Assert.Equal(CardinalityConstants.ClampSelectivity(1.0 - eqSel - 0.2), SingleTableCeCalculator.EstimateSelectivity(stats, notEq, colRefs, opts), 6);

        var likeAll = new ScaLike(new ScaColRef(sRef), new ScaConst("%", strType, false), IsNot: false);
        Assert.Equal(0.8, SingleTableCeCalculator.EstimateSelectivity(stats, likeAll, colRefs, opts), 6);

        var likePrefix = new ScaLike(new ScaColRef(sRef), new ScaConst("abc%", strType, false), IsNot: false);
        Assert.Throws<UnmodeledEstimateException>(() => SingleTableCeCalculator.EstimateSelectivity(stats, likePrefix, colRefs, opts));

        var likeContains = new ScaLike(new ScaColRef(sRef), new ScaConst("%abc%", strType, false), IsNot: false);
        Assert.Throws<UnmodeledEstimateException>(() => SingleTableCeCalculator.EstimateSelectivity(stats, likeContains, colRefs, opts));

        var filteredStats = stats.ScaleRows(100.0);
        var singleColGb = GroupByAndSetOpCeCalculator.EstimateGroupBy(filteredStats, [aRef], false, opts);
        var baseDistinct = stats.ColumnStats[aRef].DistinctCount;
        var expectedSingleColGb = GroupByAndTopCardinalityEstimator.ScaleDistinctCountForFilter(1000.0, baseDistinct, 100.0, opts.Estimator);
        Assert.Equal(Math.Min(100.0, expectedSingleColGb), singleColGb.EstimatedRows, 4);
    }

    [Fact]
    public void HistogramEvaluator_GuidAndByteArray_CompareAndInterpolateUsingSqlServerOrder()
    {
        var guidLow = new Guid("00000002-0000-0000-0000-000000000000");
        var guidMid = new Guid("00000001-0000-0000-0000-000000000001");
        var guidHigh = new Guid("00000000-0000-0000-0000-000000000003");
        Assert.True(HistogramEvaluator.CompareKeys(guidLow, guidHigh) < 0);
        var guidFrac = HistogramEvaluator.InterpolateFraction(guidMid, guidLow, guidHigh);
        Assert.InRange(guidFrac, 0.3, 0.36);

        var bytesLow = new byte[] { 0x10, 0x00 };
        var bytesMid = new byte[] { 0x18, 0x00 };
        var bytesHigh = new byte[] { 0x30, 0x00 };
        Assert.True(HistogramEvaluator.CompareKeys(bytesLow, bytesHigh) < 0);
        Assert.Equal(0.25, HistogramEvaluator.InterpolateFraction(bytesMid, bytesLow, bytesHigh), 6);
    }

    [Fact]
    public void SingleTableCe_FilteredStatsAndRelTopNullFlagsAndMultiColJoin_MatchEngine()
    {
        var opts = CardinalityModelOptions.New(160);
        var intType = new SqlType(SqlTypeCategory.Int);
        var filteredStat = new CatalogStatisticsInfo(
            "ST_Filtered", false, false, ["OrderDate"],
            Properties: new CatalogStatisticsProperties(100, 100, 1, 100, 100),
            HistogramStepsRaw: [new CatalogHistogramStep(10, "10", 0.0, 100.0, 0.0, 1.0)],
            DensityVectorRaw: [new CatalogDensityVectorEntry(["OrderDate"], 0.01, 4.0)],
            FilterDefinition: "([Status]=(1))");
        var baseStatStatus = new CatalogStatisticsInfo(
            "ST_Status", false, false, ["Status"],
            Properties: new CatalogStatisticsProperties(1000, 1000, 2, 1000, 1000),
            HistogramStepsRaw:
            [
                new CatalogHistogramStep(1, "1", 0.0, 100.0, 0.0, 1.0),
                new CatalogHistogramStep(2, "2", 0.0, 900.0, 0.0, 1.0),
            ],
            DensityVectorRaw: [new CatalogDensityVectorEntry(["Status"], 0.1, 4.0)]);
        var baseStatDate = new CatalogStatisticsInfo(
            "ST_Date", false, false, ["OrderDate"],
            Properties: new CatalogStatisticsProperties(1000, 1000, 1, 1000, 1000),
            HistogramStepsRaw: [new CatalogHistogramStep(10, "10", 0.0, 500.0, 0.0, 1.0)],
            DensityVectorRaw: [new CatalogDensityVectorEntry(["OrderDate"], 0.01, 4.0)]);
        var table = new CatalogTable(
            "dbo", "OrdersF", CatalogTableKind.Table,
            [
                new CatalogColumn("Status", intType, false, false, false, false),
                new CatalogColumn("OrderDate", intType, false, false, false, false),
            ],
            [], "ce.sql", 1, RowCount: 1000, Statistics: [baseStatStatus, baseStatDate, filteredStat]);

        var colRefs = new ColRefTable();
        var statusRef = colRefs.AllocateBaseColumn(table, table.Columns[0], "o");
        var dateRef = colRefs.AllocateBaseColumn(table, table.Columns[1], "o");
        var bindings = EquatableList.Of(new ColumnBinding("Status", statusRef), new ColumnBinding("OrderDate", dateRef));
        var stats = EngineStatsState.FromTable(table, bindings, colRefs, catalog: null, opts);

        var andPred = new ScaLogical(
            LogicalBoolOp.And,
            EquatableList.Of<ScalarOp>(
                new ScaComp(ComparisonOperator.Equal, new ScaColRef(statusRef), new ScaConst(1, intType, false), false),
                new ScaComp(ComparisonOperator.Equal, new ScaColRef(dateRef), new ScaConst(10, intType, false), false)));
        var filteredOnlySel = FilteredStatsSelector.EstimateWithFilteredStat(filteredStat, stats, dateRef, ComparisonOperator.Equal, 10, opts);
        var fullSel = SingleTableCeCalculator.EstimateSelectivity(stats, andPred, colRefs, opts);
        Assert.Equal(filteredOnlySel, fullSel, 6);

        var relTopNull = new RelTop(new RelGet(table, "o", EquatableList.Of(statusRef, dateRef), bindings), null, null, null, IsVariable: false, WithTies: false, IsNullTop: true);
        var (nullTopRows, _) = GroupByAndSetOpCeCalculator.EstimateTop(stats, relTopNull, opts);
        Assert.Equal(CardinalityConstants.DefaultTopVariableRows, nullTopRows, 6);

        var leftJoinStats = new EngineStatsState(
            1000.0, 1000.0,
            new Dictionary<ColRefId, ColRefStatInfo>
            {
                [statusRef] = new(statusRef, null, "Status", null, 10.0, 0.0, 4.0, false, false),
                [dateRef] = new(dateRef, null, "OrderDate", null, 100.0, 0.0, 4.0, false, false),
            },
            [new MultiColDensity(EquatableList.Of(statusRef, dateRef), 0.002, 8.0)],
            [],
            ConstraintProperty.Empty);
        var r1 = colRefs.AllocateBaseColumn(table, table.Columns[0], "r");
        var r2 = colRefs.AllocateBaseColumn(table, table.Columns[1], "r");
        var rightJoinStats = new EngineStatsState(
            500.0, 500.0,
            new Dictionary<ColRefId, ColRefStatInfo>
            {
                [r1] = new(r1, null, "Status", null, 10.0, 0.0, 4.0, false, false),
                [r2] = new(r2, null, "OrderDate", null, 50.0, 0.0, 4.0, false, false),
            },
            [new MultiColDensity(EquatableList.Of(r1, r2), 0.004, 8.0)],
            [],
            ConstraintProperty.Empty);
        var join = new RelJoin(
            new RelGet(table, "o", EquatableList.Of(statusRef, dateRef), bindings),
            new RelGet(table, "r", EquatableList.Of(r1, r2), EquatableList.Of(new ColumnBinding("Status", r1), new ColumnBinding("OrderDate", r2))),
            JoinKind.Inner,
            EquatableList.Of(
                new JoinColPredicate(statusRef, r1, ComparisonOperator.Equal),
                new JoinColPredicate(dateRef, r2, ComparisonOperator.Equal)));
        var (joinRows, _) = JoinCeCalculator.EstimateJoin(leftJoinStats, rightJoinStats, join, colRefs, opts);
        Assert.Equal(1000.0 * 500.0 * 0.002, joinRows, 4);

        var nonConstIn = new ScaInList(
            new ScaColRef(statusRef),
            EquatableList.Of<ScalarOp>(new ScaParam("@p1", intType), new ScaParam("@p2", intType)),
            IsNot: false);
        var singleParamSel = 1.0 / stats.ColumnStats[statusRef].DistinctCount;
        var expectedInOr = FilterCardinalityEstimator.CombineOr([singleParamSel, singleParamSel], opts);
        Assert.Equal(expectedInOr, SingleTableCeCalculator.EstimateSelectivity(stats, nonConstIn, colRefs, opts), 6);

        var multiColSemiJoin = new RelJoin(
            new RelGet(table, "o", EquatableList.Of(statusRef, dateRef), bindings),
            new RelGet(table, "r", EquatableList.Of(r1, r2), EquatableList.Of(new ColumnBinding("Status", r1), new ColumnBinding("OrderDate", r2))),
            JoinKind.LeftSemi,
            EquatableList.Of(
                new JoinColPredicate(statusRef, r1, ComparisonOperator.Equal),
                new JoinColPredicate(dateRef, r2, ComparisonOperator.Equal)));
        var (semiRows, _) = JoinCeCalculator.EstimateJoin(leftJoinStats, rightJoinStats, multiColSemiJoin, colRefs, opts);
        Assert.Equal(1000.0 * (250.0 / 500.0), semiRows, 4);
    }

    [Fact]
    public void Unit6b_MissingStatsGuess_HistogramAligner_OuterNulls_UnionAll_GroupingSets_AndSingleTableCe()
    {
        var intType = new SqlType(SqlTypeCategory.Int);
        var opts = CardinalityModelOptions.New(170);
        var colRefs = new ColRefTable();

        var tA = new CatalogTable("dbo", "T6bA", CatalogTableKind.Table, [new CatalogColumn("K", intType, false, false, false, false)], [], "a.sql", 1, RowCount: 1000);
        var tB = new CatalogTable("dbo", "T6bB", CatalogTableKind.Table, [new CatalogColumn("K", intType, false, false, false, false)], [], "b.sql", 1, RowCount: 100);
        var aK = colRefs.AllocateBaseColumn(tA, tA.Columns[0], "a");
        var bK = colRefs.AllocateBaseColumn(tB, tB.Columns[0], "b");
        var getA = new RelGet(tA, "a", EquatableList.Of(aK), EquatableList.Of(new ColumnBinding("K", aK)));
        var getB = new RelGet(tB, "b", EquatableList.Of(bK), EquatableList.Of(new ColumnBinding("K", bK)));
        var emptyA = new EngineStatsState(1000.0, 1000.0, new Dictionary<ColRefId, ColRefStatInfo>(), [], [], ConstraintProperty.Empty);
        var emptyB = new EngineStatsState(100.0, 100.0, new Dictionary<ColRefId, ColRefStatInfo>(), [], [], ConstraintProperty.Empty);
        var (guessRows, _) = JoinCeCalculator.EstimateJoin(emptyA, emptyB, new RelJoin(getA, getB, JoinKind.Inner, EquatableList.Of(new JoinColPredicate(aK, bK, ComparisonOperator.Equal))), colRefs, opts);
        Assert.Equal(1000.0, guessRows, 2);

        var skewedStat = new CatalogStatisticsInfo(
            "ST_Skew", false, false, ["K"],
            Properties: new CatalogStatisticsProperties(1000, 1000, 2, 1000, 0),
            HistogramStepsRaw:
            [
                new CatalogHistogramStep(1, "1", 0.0, 500.0, 0.0, 0.0),
                new CatalogHistogramStep(51, "51", 490.0, 10.0, 49.0, 10.0),
            ],
            DensityVectorRaw: [new CatalogDensityVectorEntry(["K"], 1.0 / 51.0, 4.0)]);
        var skewInfoL = new ColRefStatInfo(aK, tA, "K", skewedStat, 51.0, 0.0, 4.0, false, false);
        var skewInfoR = new ColRefStatInfo(bK, tB, "K", skewedStat, 51.0, 0.0, 4.0, false, false);
        var heavySel = EngineJoinHistogramAligner.EstimateEquiJoinSelectivity(new JoinSideStats(skewInfoL, 1000.0, 1000.0), new JoinOtherSideStats(skewInfoR, 1000.0, 1000.0), opts with { UseFineHistogramJoinAlignment = false });
        Assert.InRange(1000.0 * 1000.0 * heavySel, 240_000.0, 265_000.0);

        var c1 = colRefs.AllocateComputed("u1", intType, false);
        var c2 = colRefs.AllocateComputed("u2", intType, false);
        var cOut = colRefs.AllocateComputed("uOut", intType, false);
        var uL = new EngineStatsState(1000.0, 1000.0, new Dictionary<ColRefId, ColRefStatInfo> { [c1] = new(c1, null, "K", null, 50.0, 0.0, 4.0, false, false) }, [], [], ConstraintProperty.Empty);
        var uR = new EngineStatsState(1000.0, 1000.0, new Dictionary<ColRefId, ColRefStatInfo> { [c2] = new(c2, null, "K", null, 50.0, 0.0, 4.0, false, false) }, [], [], ConstraintProperty.Empty);
        var (_, uOutStats) = GroupByAndSetOpCeCalculator.EstimateUnionAll(uL, uR, [new UnionColumnMap(cOut, c1, c2)], opts);
        Assert.Equal(75.0, uOutStats.ColumnStats[cOut].DistinctCount, 4);

        var gbA = colRefs.AllocateComputed("gA", intType, false);
        var gbB = colRefs.AllocateComputed("gB", intType, false);
        var gbStats = new EngineStatsState(1000.0, 1000.0, new Dictionary<ColRefId, ColRefStatInfo>
        {
            [gbA] = new(gbA, null, "A", null, 10.0, 0.0, 4.0, false, false),
            [gbB] = new(gbB, null, "B", null, 20.0, 0.0, 4.0, false, false),
        }, [], [], ConstraintProperty.Empty);
        var (rollupRows, _) = GroupByAndSetOpCeCalculator.EstimateGroupBy(gbStats, [gbA, gbB], hasGroupingSets: true, opts, [[gbA, gbB], [gbA], []]);
        var expectedRollup = GroupByAndSetOpCeCalculator.EstimateGroupBy(gbStats, [gbA, gbB], false, opts).EstimatedRows
            + GroupByAndSetOpCeCalculator.EstimateGroupBy(gbStats, [gbA], false, opts).EstimatedRows
            + 1.0;
        Assert.Equal(expectedRollup, rollupRows, 6);

        Assert.Throws<UnmodeledEstimateException>(() => GroupByAndSetOpCeCalculator.EstimateGroupBy(gbStats, [gbA, gbB], hasGroupingSets: true, opts));

        var cUnique = colRefs.AllocateComputed("uniq", intType, false);
        var cOther = colRefs.AllocateComputed("other", intType, false);
        var filteredUniqueStats = new EngineStatsState(
            200.0, 10_000.0,
            new Dictionary<ColRefId, ColRefStatInfo>
            {
                [cUnique] = new(cUnique, tA, "Uniq", null, 200.0, 0.0, 4.0, IsUnique: true, IsAscendingKey: true),
                [cOther] = new(cOther, null, "Other", null, 50.0, 0.0, 4.0, false, false),
            },
            [], [], ConstraintProperty.Empty);
        var (afterUniq, _) = SingleTableCeCalculator.EstimateSelect(
            filteredUniqueStats,
            new ScaComp(ComparisonOperator.Equal, new ScaColRef(cUnique), new ScaConst(7, intType, false)),
            colRefs,
            opts with { DisableOneRowFloor = true });
        Assert.Equal(1.0, afterUniq, 4);

        var noStatsTableStats = new EngineStatsState(1000.0, 1000.0, new Dictionary<ColRefId, ColRefStatInfo>(), [], [], ConstraintProperty.Empty);
        var btwSel = SingleTableCeCalculator.EstimateSelectivity(
            noStatsTableStats,
            new ScaBetween(new ScaColRef(aK), new ScaConst(1, intType, false), new ScaConst(10, intType, false), IsNot: false),
            colRefs,
            opts);
        Assert.InRange(btwSel * 1000.0, 89.0, 91.0);

        var paramBtwSel = SingleTableCeCalculator.EstimateSelectivity(
            noStatsTableStats,
            new ScaBetween(new ScaColRef(aK), new ScaParam("@lo", intType), new ScaParam("@hi", intType), IsNot: false),
            colRefs,
            opts);
        Assert.InRange(paramBtwSel * 1000.0, 160.0, 168.0);

        var loRightConstraint = ConstraintProperty.ExtractFromScalar(
            new ScaComp(ComparisonOperator.Equal, new ScaColRef(bK), new ScaConst(5, intType, false)), (new ScaComp(ComparisonOperator.Equal, new ScaColRef(bK), new ScaConst(5, intType, false))).UsedColRefs());
        var leftOuterIn = new EngineStatsState(100.0, 100.0, new Dictionary<ColRefId, ColRefStatInfo> { [aK] = new(aK, null, "K", null, 10.0, 0.0, 4.0, false, false) }, [], [], ConstraintProperty.Empty);
        var rightOuterIn = new EngineStatsState(50.0, 50.0, new Dictionary<ColRefId, ColRefStatInfo> { [bK] = new(bK, null, "K", null, 50.0, 0.0, 4.0, false, false) }, [], [], loRightConstraint);
        var (_, roStats) = JoinCeCalculator.EstimateJoin(
            leftOuterIn, rightOuterIn,
            new RelJoin(getA, getB, JoinKind.RightOuter, EquatableList.Of(new JoinColPredicate(aK, bK, ComparisonOperator.Equal))),
            colRefs, opts);
        Assert.True(roStats.Constraints.Domains.ContainsKey(bK));
        Assert.True(roStats.ColumnStats[aK].NullFraction > 0.0);

        var nonEqSemi = JoinCeCalculator.EstimateJoin(
            uL, uR,
            new RelJoin(getA, getB, JoinKind.LeftSemi, EquatableList.Of(new JoinColPredicate(c1, c2, ComparisonOperator.LessThan))),
            colRefs, opts);
        Assert.True(nonEqSemi.EstimatedRows < 1000.0);

        var emptyLeft = new EngineStatsState(0.0, 0.0, leftOuterIn.ColumnStats, [], [], ConstraintProperty.Empty);
        var (loEmptyRows, _) = JoinCeCalculator.EstimateJoin(
            emptyLeft, rightOuterIn,
            new RelJoin(getA, getB, JoinKind.LeftOuter, EquatableList.Of(new JoinColPredicate(aK, bK, ComparisonOperator.Equal)),
                new ScaComp(ComparisonOperator.GreaterThan, new ScaColRef(aK), new ScaConst(0, intType, false))),
            colRefs, opts with { DisableOneRowFloor = true });
        Assert.Equal(0.0, loEmptyRows, 6);

        var notBetweenOneNullSel = SingleTableCeCalculator.EstimateSelectivity(
            noStatsTableStats,
            new ScaBetween(new ScaColRef(aK), new ScaConst(null, intType, true), new ScaConst(5, intType, false), IsNot: true),
            colRefs,
            opts);
        Assert.True(notBetweenOneNullSel > 0.0);

        var partialOr = new ScaLogical(
            LogicalBoolOp.Or,
            EquatableList.Of<ScalarOp>(
                new ScaComp(ComparisonOperator.Equal, new ScaColRef(aK), new ScaConst(1, intType, false)),
                new ScaUnsupported("unsupported", ColRefSet.Empty)));
        Assert.Null(EngineCardinalityBridge.ToFilterPredicate(partialOr, colRefs));
    }

    [Fact]
    public void HistogramDistinctSampler_SumsPerStepSampledGroups_AndRejectsStaleOrFullSelectivity()
    {
        var stat = new CatalogStatisticsInfo(
            "S",
            false,
            false,
            HistogramStepsRaw:
            [
                new CatalogHistogramStep(1, "1", 0.0, 10.0, 0.0, 0.0),
                new CatalogHistogramStep(5, "5", 30.0, 10.0, 3.0, 10.0),
            ]);

        Assert.True(HistogramDistinctSampler.TryDistinctAtSelectivity(stat, 50.0, 0.2, out var distinct));
        Assert.Equal(4.5872892188684364, distinct, 9);

        Assert.False(HistogramDistinctSampler.TryDistinctAtSelectivity(stat, 60.0, 0.2, out _));
        Assert.False(HistogramDistinctSampler.TryDistinctAtSelectivity(stat, 50.0, 1.0, out _));
    }
}
