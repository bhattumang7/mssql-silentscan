using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Engine.Rules;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class JoinDistinctEstimateTests
{
    [Fact]
    public void GroupByIsNotPushedAgainBelowAJoinSideThatIsAlreadyGroupedOnThoseColumns()
    {
        var catalog = new DatabaseCatalog();
        var left = Table("GroupA");
        var right = Table("GroupC");
        catalog.AddOrReplace(left);
        catalog.AddOrReplace(right);
        var colRefs = new ColRefTable();
        var leftK = colRefs.AllocateBaseColumn(left, left.Columns[0], "a");
        var leftJ = colRefs.AllocateBaseColumn(left, left.Columns[1], "a");
        var rightK = colRefs.AllocateBaseColumn(right, right.Columns[0], "c");
        var rightJ = colRefs.AllocateBaseColumn(right, right.Columns[1], "c");
        var leftGet = new RelGet(left, "a", EquatableList.Of(leftK, leftJ), EquatableList.Of(new ColumnBinding("k", leftK), new ColumnBinding("j", leftJ)));
        var rightGet = new RelGet(right, "c", EquatableList.Of(rightK, rightJ), EquatableList.Of(new ColumnBinding("k", rightK), new ColumnBinding("j", rightJ)));
        var join = new RelJoin(leftGet, rightGet, JoinKind.Inner, EquatableList.Of(new JoinColPredicate(leftK, rightK, ComparisonOperator.Equal)));
        var keys = EquatableList.Of(leftJ, rightJ);
        var groupBy = new RelGroupBy(join, keys, keys, HasAggregateExpressions: false);

        var options = CardinalityModelOptions.New(160);
        var memo = new EngineMemo(colRefs, catalog);
        var rootId = memo.InsertRelOp(groupBy, options);
        var context = new EngineRuleContext(
            memo,
            rootId,
            EngineStages.Search1,
            new SearchSettings(options, CostModelContext.Serial(160)),
            new RequiredProperties(EquatableList<ColRefSortKey>.Empty, false),
            new SearchSwitches(false, false, false, false, false, false),
            (_, _) => null);
        var rule = new GbAggBeforeJoinRule();

        var pushed = Assert.Single(rule.Apply(memo.GetGroup(rootId).Expressions[0], context).ToList());

        Assert.Empty(rule.Apply(pushed.LogicalExpr!, context).ToList());
    }

    [Fact]
    public void ColumnsOfBothSidesAreScaledByEveryEdgeColumn()
    {
        var join = JoinOn(100, 1, ComparisonOperator.Equal);

        var groups = Distinct(join, [join.LeftJ, join.RightJ], true);

        Assert.InRange(groups, 99.998, 99.999);
    }

    [Fact]
    public void AJoinColumnOfAHalfMatchedKeyTakesTheDistinctCountOfTheJoinHistogram()
    {
        var join = JoinOn(100, 51, ComparisonOperator.Equal, reducedOnLeft: true);

        var groups = Distinct(join, [join.LeftK, join.RightJ], true);

        Assert.InRange(groups, 327.41, 327.43);
    }

    [Fact]
    public void AColumnOfTheReducedSideIsSampledWithTheRowShareOfTheEdge()
    {
        var join = JoinOn(100, 51, ComparisonOperator.Equal);

        var groups = Distinct(join, [join.RightJ], true);

        Assert.InRange(groups, 9.993, 9.995);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheJoinColumnOfAnAntiSemiJoinIsCountedFromTheAntiJoinHistogram(bool useContext)
    {
        var join = JoinOn(100, 11, ComparisonOperator.Equal, kind: JoinKind.LeftAntiSemi);

        var groups = Distinct(join, [join.LeftK], useContext);

        Assert.InRange(join.State.RowCount, 109.999, 110.001);
        Assert.InRange(groups, 10.999, 11.001);
    }

    [Fact]
    public void AnotherColumnOfAnAntiSemiJoinIsSampledWithTheRowShareOfTheFilter()
    {
        var join = JoinOn(100, 11, ComparisonOperator.Equal, kind: JoinKind.LeftAntiSemi);

        var groups = Distinct(join, [join.LeftJ], true);

        Assert.InRange(groups, 9.99, 10.001);
    }

    [Fact]
    public void TheJoinColumnOfARightAntiSemiJoinIsCountedFromTheAntiJoinHistogram()
    {
        var join = JoinOn(100, 11, ComparisonOperator.Equal, reducedOnLeft: true, kind: JoinKind.RightAntiSemi);

        var groups = Distinct(join, [join.RightK], true);

        Assert.InRange(groups, 10.999, 11.001);
    }

    [Fact]
    public void ASingleColumnOfARangeEdgeIsCountedFromTheJoinHistogramOfThatSide()
    {
        var join = JoinOn(100, 1, ComparisonOperator.LessThan);

        var groups = Distinct(join, [join.RightK], true);

        Assert.InRange(groups, 98.999, 99.001);
    }

    [Fact]
    public void BothColumnsOfARangeEdgeAreCombinedFromTheHistogramsOfTheJoin()
    {
        var join = JoinOn(100, 1, ComparisonOperator.LessThan);
        var state = Shaped(join, 49_995.0, join.Predicates);

        var groups = JoinCollectionDistinct.TryEstimate(state, [join.LeftK, join.RightK], true, CardinalityModelOptions.New(160));

        Assert.InRange(Assert.NotNull(groups), 9_839.70, 9_839.74);
    }

    [Fact]
    public void AJoinEstimatedWithAnUpperBoundHasNoEdges()
    {
        var join = JoinOn(100, 51, ComparisonOperator.Equal);
        var state = Shaped(
            join,
            1_000.0,
            EquatableList.Of(
                new JoinColPredicate(join.LeftK, join.RightK, ComparisonOperator.Equal),
                new JoinColPredicate(join.LeftJ, join.RightJ, ComparisonOperator.NotEqual)));

        var groups = JoinCollectionDistinct.TryEstimate(state, [join.LeftK, join.RightJ], true, CardinalityModelOptions.New(160));

        Assert.InRange(Assert.NotNull(groups), 653.06, 653.08);
    }

    [Fact]
    public void AnEdgeHistogramIsBuiltFromSidesReducedByTheOtherEdges()
    {
        var join = JoinOn(100, 51, ComparisonOperator.Equal);
        var state = Shaped(
            join,
            153.12242,
            EquatableList.Of(
                new JoinColPredicate(join.LeftK, join.RightK, ComparisonOperator.Equal),
                new JoinColPredicate(join.LeftJ, join.RightJ, ComparisonOperator.Equal)));

        var groups = JoinCollectionDistinct.TryEstimate(state, [join.LeftK, join.LeftJ], true, CardinalityModelOptions.New(160));

        Assert.InRange(Assert.NotNull(groups), 95.40, 95.42);
    }

    [Fact]
    public void AnEdgeColumnThatNoStatisticCoversWithTheOtherColumnIsCountedFromTheEdge()
    {
        var join = JoinOn(100, 1, ComparisonOperator.LessThan);

        var groups = Distinct(join, [join.LeftK, join.LeftJ], false);

        Assert.InRange(groups, 653.0, 653.2);
    }

    [Fact]
    public void ASingleJoinColumnWithoutStatisticsIsGuessedFromTheRowsOfThatColumn()
    {
        var join = JoinOn(100, 1, ComparisonOperator.Equal, statistics: false);

        var groups = Distinct(join, [join.LeftK], false);

        Assert.InRange(groups, 9.999, 10.001);
    }

    [Theory]
    [InlineData(1_000.0, 1.0)]
    [InlineData(0.0, 0.0)]
    public void ColumnsOfNeitherSideAreCappedByTheJoinRows(double rows, double expected)
    {
        var join = JoinOn(100, 1, ComparisonOperator.Equal);
        var left = join.Left;
        var state = new EngineStatsState(rows, 1_000, left.ColumnStats, left.MultiColDensities, left.FilteredStats, left.Constraints)
            .WithJoinShape(new JoinShape([], [])
            {
                Collection = new JoinCollection(left, join.Right, join.Predicates, rows),
            });

        var groups = JoinCollectionDistinct.TryEstimate(state, [join.Outside], true, CardinalityModelOptions.New(160));

        Assert.Equal(expected, Assert.NotNull(groups), 6);
    }

    [Theory]
    [InlineData(false, true, 10.99406)]
    [InlineData(true, false, 100.0)]
    [InlineData(true, true, 109.55765)]
    public void ALeftJoinAddsTheUnmatchedPreservedRowsToTheGroups(bool preservedColumn, bool nullExtendedColumn, double expected)
    {
        var join = JoinOn(100, 51, ComparisonOperator.Equal);
        var state = Shaped(join, 1_000.0, join.Predicates, JoinKind.LeftOuter, 500.0, 0.0);
        List<ColRefId> columns = [];
        if (preservedColumn)
        {
            columns.Add(nullExtendedColumn ? join.LeftJ : join.LeftK);
        }

        if (nullExtendedColumn)
        {
            columns.Add(join.RightJ);
        }

        var groups = JoinCollectionDistinct.TryEstimate(state, columns, true, CardinalityModelOptions.New(160));

        Assert.InRange(Assert.NotNull(groups), expected - 0.002, expected + 0.002);
    }

    [Theory]
    [InlineData(false, true, 10.99406)]
    [InlineData(true, false, 100.0)]
    [InlineData(true, true, 109.55765)]
    public void ARightJoinAddsTheUnmatchedPreservedRowsAsTheMirroredLeftJoinDoes(bool preservedColumn, bool nullExtendedColumn, double expected)
    {
        var join = JoinOn(100, 51, ComparisonOperator.Equal, reducedOnLeft: true);
        var state = Shaped(join, 1_000.0, join.Predicates, JoinKind.RightOuter, 0.0, 500.0);
        List<ColRefId> columns = [];
        if (preservedColumn)
        {
            columns.Add(nullExtendedColumn ? join.RightJ : join.RightK);
        }

        if (nullExtendedColumn)
        {
            columns.Add(join.LeftJ);
        }

        var groups = JoinCollectionDistinct.TryEstimate(state, columns, true, CardinalityModelOptions.New(160));

        Assert.InRange(Assert.NotNull(groups), expected - 0.002, expected + 0.002);
    }

    [Fact]
    public void TheNullGroupOfALeftJoinIsCountedOnceForTheNullExtendedJoinColumn()
    {
        var join = JoinOn(100, 51, ComparisonOperator.Equal);
        var state = Shaped(join, 1_000.0, join.Predicates, JoinKind.LeftOuter, 500.0, 0.0);

        var groups = JoinCollectionDistinct.TryEstimate(state, [join.RightK], true, CardinalityModelOptions.New(160));

        Assert.InRange(Assert.NotNull(groups), 50.999, 51.001);
    }

    [Fact]
    public void BothJoinColumnsOfAFullJoinAddTheUnmatchedRowsOfEachSide()
    {
        var join = JoinOn(100, 51, ComparisonOperator.Equal);
        var state = Shaped(join, 1_050.0, join.Predicates, JoinKind.FullOuter, 500.0, 50.0);

        var groups = JoinCollectionDistinct.TryEstimate(state, [join.LeftK, join.RightK], true, CardinalityModelOptions.New(160));

        Assert.InRange(Assert.NotNull(groups), 561.11, 561.12);
    }

    [Fact]
    public void AColumnOfOneSideOfAFullJoinAddsOneGroupForTheOtherSide()
    {
        var join = JoinOn(100, 51, ComparisonOperator.Equal);
        var state = Shaped(join, 1_050.0, join.Predicates, JoinKind.FullOuter, 500.0, 50.0);

        var groups = JoinCollectionDistinct.TryEstimate(state, [join.RightJ], true, CardinalityModelOptions.New(160));

        Assert.InRange(Assert.NotNull(groups), 10.999, 11.001);
    }

    [Fact]
    public void APlainColumnOfTheNullExtendedSideCarriesTheNullRowsOfTheOuterJoin()
    {
        var options = CardinalityModelOptions.New(160);
        var colRefs = new ColRefTable();
        var (manyGet, manyState) = Leaf(colRefs, SingleColumnStatistics("JoinA", 1_000, 100, 1, true), "a", options);
        var (fewGet, fewState) = Leaf(colRefs, SingleColumnStatistics("JoinB", 100, 100, 51, true), "d", options);
        var predicates = EquatableList.Of(new JoinColPredicate(manyGet.OutputCols[0], fewGet.OutputCols[0], ComparisonOperator.Equal));
        var join = new RelJoin(manyGet, fewGet, JoinKind.LeftOuter, predicates);

        var (_, state) = JoinCeCalculator.EstimateJoin(manyState, fewState, join, colRefs, options);

        var extended = state.ColumnStats[fewGet.OutputCols[1]].AlignedHistogram;
        Assert.NotNull(extended);
        Assert.Equal(100.0, extended.NullRows, 3);
        Assert.Equal(200.0, extended.TotalRows, 3);
        Assert.Null(state.ColumnStats[manyGet.OutputCols[1]].AlignedHistogram);
    }

    [Fact]
    public void ASimpleJoinCountsAnEquivalentColumnOfAJoinChildFromBothSides()
    {
        var join = JoinOn(100, 51, ComparisonOperator.Equal);
        var state = Shaped(join, 500.0, join.Predicates);

        var rows = JoinCollectionDistinct.SimpleJoinCardForColumns(state, ColRefSet.From([join.LeftK]), CardinalityModelOptions.New(160));

        Assert.Equal(500.0, Assert.NotNull(rows), 6);
    }

    [Fact]
    public void ASimpleJoinCountsAnEdgeColumnOfAnOuterJoinChildFromBothSides()
    {
        var join = JoinOn(100, 51, ComparisonOperator.Equal);
        var state = Shaped(join, 1_000.0, join.Predicates, JoinKind.LeftOuter, 500.0, 0.0);

        var rows = JoinCollectionDistinct.SimpleJoinCardForColumns(state, ColRefSet.From([join.RightK]), CardinalityModelOptions.New(160));

        Assert.Equal(1_000.0, Assert.NotNull(rows), 6);
    }

    [Theory]
    [InlineData(160, true, false, 68.992386)]
    [InlineData(160, false, true, 7.0)]
    [InlineData(160, true, true, 105.50631)]
    [InlineData(170, true, false, 11.0)]
    [InlineData(170, false, true, 7.0)]
    [InlineData(170, true, true, 61.673691)]
    public void PreservedColumnsOverANullTestAreCountedByTheLevel(int level, bool key, bool other, double expected)
    {
        var filtered = NullTestOverLeftJoin(
            SingleColumnStatistics("JoinA", 1_000, 100, 1, true, 7),
            SingleColumnStatistics("JoinB", 100, 100, 11, true),
            CardinalityModelOptions.New(level));
        List<ColRefId> columns = [];
        if (key)
        {
            columns.Add(filtered.LeftK);
        }

        if (other)
        {
            columns.Add(filtered.LeftJ);
        }

        var (groups, _) = GroupByAndSetOpCeCalculator.EstimateGroupBy(filtered.State, columns, false, CardinalityModelOptions.New(level));

        Assert.InRange(filtered.State.RowCount, 109.999, 110.001);
        Assert.InRange(groups, expected - 0.001, expected + 0.001);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NullExtendedColumnsOverANullTestAreSampledFromTheFilteredOuterJoin(bool testedColumn)
    {
        var options = CardinalityModelOptions.New(160);
        var filtered = NullTestOverLeftJoin(
            SingleColumnStatistics("JoinL", 10_000, 100, 0, true),
            SingleColumnStatistics("JoinR", 2_000, 50, 0, true),
            options);
        List<ColRefId> columns = testedColumn ? [filtered.RightK, filtered.RightJ] : [filtered.RightJ];

        var (groups, _) = GroupByAndSetOpCeCalculator.EstimateGroupBy(filtered.State, columns, false, options);

        Assert.InRange(filtered.State.RowCount, 4_999.999, 5_000.001);
        Assert.InRange(groups, 10.913771, 10.915771);
    }

    private sealed record NullTested(EngineStatsState State, ColRefId LeftK, ColRefId LeftJ, ColRefId RightK, ColRefId RightJ);

    private static NullTested NullTestOverLeftJoin(CatalogTable preserved, CatalogTable extended, CardinalityModelOptions options)
    {
        var colRefs = new ColRefTable();
        var (leftGet, leftState) = Leaf(colRefs, preserved, "a", options);
        var (rightGet, rightState) = Leaf(colRefs, extended, "b", options);
        var predicates = EquatableList.Of(new JoinColPredicate(leftGet.OutputCols[0], rightGet.OutputCols[0], ComparisonOperator.Equal));
        var (_, outer) = JoinCeCalculator.EstimateJoin(leftState, rightState, new RelJoin(leftGet, rightGet, JoinKind.LeftOuter, predicates), colRefs, options);
        var (rows, anti) = JoinCeCalculator.EstimateJoin(leftState, rightState, new RelJoin(leftGet, rightGet, JoinKind.LeftAntiSemi, predicates), colRefs, options);
        var state = anti.WithFilteredOuterJoin(EngineMemo.FilteredOuterJoinStats(outer, rows, [rightGet.OutputCols[0]], options));

        return new NullTested(state, leftGet.OutputCols[0], leftGet.OutputCols[1], rightGet.OutputCols[0], rightGet.OutputCols[1]);
    }

    private sealed record Joined(
        EngineStatsState State,
        EngineStatsState Left,
        EngineStatsState Right,
        EquatableList<JoinColPredicate> Predicates,
        ColRefId LeftK,
        ColRefId LeftJ,
        ColRefId RightK,
        ColRefId RightJ,
        ColRefId Outside);

    private static EngineStatsState Shaped(
        Joined join,
        double rows,
        EquatableList<JoinColPredicate> predicates,
        JoinKind kind = JoinKind.Inner,
        double leftUnmatched = 0.0,
        double rightUnmatched = 0.0)
    {
        var left = join.Left;
        var relation = new RelJoin(
            new RelGet(Table("ShapeLeft"), "a", EquatableList<ColRefId>.Empty, EquatableList<ColumnBinding>.Empty),
            new RelGet(Table("ShapeRight"), "d", EquatableList<ColRefId>.Empty, EquatableList<ColumnBinding>.Empty),
            kind,
            predicates);
        return new EngineStatsState(rows, 1_000, left.ColumnStats, left.MultiColDensities, left.FilteredStats, left.Constraints)
            .WithJoinShape(JoinShape.Of(left, join.Right, relation, rows, leftUnmatched, rightUnmatched));
    }

    private static double Distinct(Joined join, List<ColRefId> columns, bool useContext) =>
        Assert.NotNull(JoinCollectionDistinct.TryEstimate(join.State, columns, useContext, CardinalityModelOptions.New(160)));

    private static Joined JoinOn(
        int rows,
        int firstKey,
        ComparisonOperator op,
        bool statistics = true,
        bool reducedOnLeft = false,
        JoinKind kind = JoinKind.Inner)
    {
        var many = SingleColumnStatistics("JoinA", 1_000, 100, 1, statistics);
        var few = SingleColumnStatistics("JoinB", rows, 100, firstKey, statistics);
        var colRefs = new ColRefTable();
        var options = CardinalityModelOptions.New(160);
        var (manyGet, manyState) = Leaf(colRefs, many, "a", options);
        var (fewGet, fewState) = Leaf(colRefs, few, "d", options);
        var (leftGet, leftState) = reducedOnLeft ? (fewGet, fewState) : (manyGet, manyState);
        var (rightGet, rightState) = reducedOnLeft ? (manyGet, manyState) : (fewGet, fewState);
        var predicates = EquatableList.Of(new JoinColPredicate(leftGet.OutputCols[0], rightGet.OutputCols[0], op));
        var join = new RelJoin(leftGet, rightGet, kind, predicates);
        var (_, state) = JoinCeCalculator.EstimateJoin(leftState, rightState, join, colRefs, options);
        var outside = colRefs.AllocateBaseColumn(many, many.Columns[1], "other");

        return new Joined(
            state,
            leftState,
            rightState,
            predicates,
            leftGet.OutputCols[0],
            leftGet.OutputCols[1],
            rightGet.OutputCols[0],
            rightGet.OutputCols[1],
            outside);
    }

    private static (RelGet Get, EngineStatsState State) Leaf(
        ColRefTable colRefs,
        CatalogTable table,
        string alias,
        CardinalityModelOptions options)
    {
        var k = colRefs.AllocateBaseColumn(table, table.Columns[0], alias);
        var j = colRefs.AllocateBaseColumn(table, table.Columns[1], alias);
        var bindings = EquatableList.Of(new ColumnBinding("k", k), new ColumnBinding("j", j));
        return (new RelGet(table, alias, EquatableList.Of(k, j), bindings), EngineStatsState.FromTable(table, bindings, colRefs, null, options));
    }

    private static CatalogTable SingleColumnStatistics(string name, long rows, int keys, int firstKey, bool statistics, int others = 10)
    {
        var type = new SqlType(SqlTypeCategory.Int);
        CatalogStatisticsInfo[] all =
        [
            new("ST_k", false, false, ["k"], HistogramStepsRaw: Steps(rows, keys, firstKey), DensityVectorRaw: [new CatalogDensityVectorEntry(["k"], 1.0 / keys, 4.0)]),
            new("ST_j", false, false, ["j"], HistogramStepsRaw: Steps(rows, others, 1), DensityVectorRaw: [new CatalogDensityVectorEntry(["j"], 1.0 / others, 4.0)]),
        ];
        return new CatalogTable(
            "dbo",
            name,
            CatalogTableKind.Table,
            [new CatalogColumn("k", type, false, false, false, false), new CatalogColumn("j", type, false, false, false, false)],
            [],
            "test.sql",
            1,
            Statistics: statistics ? all : [],
            RowCount: rows);
    }

    private static CatalogHistogramStep[] Steps(long rows, int values, int first) =>
        [.. Enumerable.Range(first, values).Select(v => new CatalogHistogramStep((long)v, null, 0.0, (double)rows / values, 0.0, 1.0))];

    private static CatalogTable Table(string name) => new(
        "dbo",
        name,
        CatalogTableKind.Table,
        [
            new CatalogColumn("k", new SqlType(SqlTypeCategory.Int), false, false, false, false),
            new CatalogColumn("j", new SqlType(SqlTypeCategory.Int), false, false, false, false),
        ],
        [],
        "test.sql",
        1,
        RowCount: 100);
}
