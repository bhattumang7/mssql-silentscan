using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;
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

        Assert.Equal(15.0, GroupByAndTopCardinalityEstimator.EstimateTop(100.0, 25, null, 85, false, at150), 6);
        Assert.Equal(100.0, GroupByAndTopCardinalityEstimator.EstimateTop(500.0, null, null, 0, true, at150), 6);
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

        Assert.Equal(100.0, baseEst, 6);
        Assert.Equal(100.0, simpleEst, 6);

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
        Assert.Equal(100.0, semiRows, 3);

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

        var andWithExtra = new AndFilterPredicate(
        [
            new ColumnComparisonPredicate("K", ComparisonOperator.Equal, 1),
            new ColumnComparisonPredicate("M", ComparisonOperator.Equal, 2),
            new ColumnComparisonPredicate("R", ComparisonOperator.GreaterThan, 10),
        ]);
        var andRows = FilterCardinalityEstimator.EstimateRows(table, andWithExtra, opts160);
        Assert.InRange(andRows, 10.0, 60.0);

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
}
