using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Optimizer.Engine.Rules;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;
using Xunit;

namespace SilentScan.Tests.Unit;

public sealed class OuterRewindHistogramTests
{
    [Theory]
    [InlineData(30.0, 9.0)]
    [InlineData(3.0, 0.0)]
    [InlineData(1.5, 0.0)]
    [InlineData(0.0, 0.0)]
    public void CardRewindsScalesEveryBucketToTheCard(double card, double expected)
    {
        var buckets = new[] { new RewindBucket(1.0, 1.0), new RewindBucket(1.0, 1.0), new RewindBucket(1.0, 1.0) };

        Assert.Equal(expected, CorrelatedExecutionModel.CardRewinds(buckets, 3.0, card), 10);
    }

    [Fact]
    public void CardRewindsWeighsRangeBucketsByTheirDistinctValues()
    {
        var buckets = new[] { new RewindBucket(4.0, 2.0), new RewindBucket(1.0, 1.0), new RewindBucket(1.0, 1.0) };

        Assert.Equal(2.6, CorrelatedExecutionModel.CardRewinds(buckets, 10.0, 20.0), 10);
    }

    [Fact]
    public void CardRewindsOfAnEmptyHistogramIsZero() =>
        Assert.Equal(0.0, CorrelatedExecutionModel.CardRewinds([], 0.0, 30.0));

    [Fact]
    public void CrossJoinKeepsTheShapeOfTheSideHistogram()
    {
        var fixture = new Fixture();
        var group = fixture.Insert(new RelJoin(fixture.OtherGet, fixture.Get, JoinKind.Inner, EquatableList<JoinColPredicate>.Empty));

        Assert.True(OuterRewindHistogram.TryEstimate(fixture.Memo, group, fixture.Key, 160, out var rewinds));
        Assert.Equal((group.EstimatedRows / 3.0) - 1.0, rewinds!.Value, 8);
    }

    [Fact]
    public void CrossJoinReadsTheOverlapHistogramFromTheSideThatOwnsTheColumn()
    {
        var fixture = new Fixture();
        var group = fixture.Insert(new RelJoin(fixture.OtherGet, fixture.Get, JoinKind.Inner, EquatableList<JoinColPredicate>.Empty));
        var leaf = fixture.Insert(fixture.Get);

        Assert.Same(leaf.Stats, OuterRewindHistogram.SourceStats(fixture.Memo, group, fixture.Key));
    }

    [Fact]
    public void JoinWithAPredicateKeepsItsOwnStats()
    {
        var fixture = new Fixture();
        var predicates = EquatableList.Of(new JoinColPredicate(fixture.Other, fixture.Key, ComparisonOperator.Equal));
        var group = fixture.Insert(new RelJoin(fixture.OtherGet, fixture.Get, JoinKind.Inner, predicates));

        Assert.Same(group.Stats, OuterRewindHistogram.SourceStats(fixture.Memo, group, fixture.Key));
    }

    [Fact]
    public void LeafHistogramWithoutDuplicatesGivesNoRewinds()
    {
        var fixture = new Fixture();

        Assert.True(OuterRewindHistogram.TryEstimate(fixture.Memo, fixture.Insert(fixture.Get), fixture.Key, 160, out var rewinds));
        Assert.Equal(0.0, rewinds);
    }

    [Fact]
    public void FilterOnAnotherColumnSamplesTheHistogram()
    {
        var fixture = new Fixture();
        var filter = new ScaComp(ComparisonOperator.Equal, new ScaColRef(fixture.DuplicateFilter), new ScaConst(1, new SqlType(SqlTypeCategory.Int), false));
        var group = fixture.Insert(new RelSelect(fixture.DuplicateGet, filter));

        Assert.True(group.EstimatedRows < 100.0);
        Assert.True(OuterRewindHistogram.TryEstimate(fixture.Memo, group, fixture.DuplicateKey, 160, out var rewinds));
        Assert.Equal(Math.Max(0.0, group.EstimatedRows - 1.0), rewinds!.Value, 6);
    }

    [Fact]
    public void FilterOnTheColumnItselfRestrictsTheHistogram()
    {
        var fixture = new Fixture();
        var filter = new ScaComp(ComparisonOperator.Equal, new ScaColRef(fixture.DuplicateKey), new ScaConst(1, new SqlType(SqlTypeCategory.Int), false));
        var group = fixture.Insert(new RelSelect(fixture.DuplicateGet, filter));

        Assert.True(OuterRewindHistogram.TryEstimate(fixture.Memo, group, fixture.DuplicateKey, 160, out var rewinds));
        Assert.Equal(group.EstimatedRows - 1.0, rewinds!.Value, 6);
    }

    [Fact]
    public void JoinWithAPredicateIsNotModelled()
    {
        var fixture = new Fixture();
        var predicates = EquatableList.Of(new JoinColPredicate(fixture.Other, fixture.Key, ComparisonOperator.Equal));
        var group = fixture.Insert(new RelJoin(fixture.OtherGet, fixture.Get, JoinKind.Inner, predicates));

        Assert.False(OuterRewindHistogram.TryEstimate(fixture.Memo, group, fixture.Key, 160, out _));
    }

    [Fact]
    public void ColumnWithoutAHistogramLeavesRewindsToTheAverage()
    {
        var fixture = new Fixture();

        Assert.True(OuterRewindHistogram.TryEstimate(fixture.Memo, fixture.Insert(fixture.OtherGet), fixture.Other, 160, out var rewinds));
        Assert.Null(rewinds);
    }

    private sealed class Fixture
    {
        public Fixture()
        {
            var catalog = CatalogBuilder.Build([SqlScriptParser.ParseText(
                "t.sql",
                "CREATE TABLE dbo.P (K INT NOT NULL); CREATE TABLE dbo.A (Id INT NOT NULL); CREATE TABLE dbo.M (K INT NOT NULL, V INT NOT NULL);")]);
            var p = catalog.Find("dbo.P")! with
            {
                RowCount = 3,
                Statistics = [Statistics([Step(1, 1.0), Step(2, 1.0), Step(3, 1.0)], 3)],
            };
            var a = catalog.Find("dbo.A")! with { RowCount = 10 };
            var m = catalog.Find("dbo.M")! with { RowCount = 100, Statistics = [Statistics([Step(1, 100.0)], 100)] };
            var cols = new ColRefTable();
            Key = cols.AllocateBaseColumn(p, p.Columns[0], "p");
            Other = cols.AllocateBaseColumn(a, a.Columns[0], "a");
            DuplicateKey = cols.AllocateBaseColumn(m, m.Columns[0], "m");
            DuplicateFilter = cols.AllocateBaseColumn(m, m.Columns[1], "m");
            Get = new RelGet(p, "p", EquatableList.Of(Key), EquatableList.Of(new ColumnBinding("K", Key)));
            OtherGet = new RelGet(a, "a", EquatableList.Of(Other), EquatableList.Of(new ColumnBinding("Id", Other)));
            DuplicateGet = new RelGet(
                m,
                "m",
                EquatableList.Of(DuplicateKey, DuplicateFilter),
                EquatableList.Of(new ColumnBinding("K", DuplicateKey), new ColumnBinding("V", DuplicateFilter)));
            Memo = new EngineMemo(cols);
        }

        public EngineMemo Memo { get; }

        public ColRefId Key { get; }

        public ColRefId Other { get; }

        public ColRefId DuplicateKey { get; }

        public ColRefId DuplicateFilter { get; }

        public RelGet Get { get; }

        public RelGet OtherGet { get; }

        public RelGet DuplicateGet { get; }

        public EngineGroup Insert(RelOp op) => Memo.GetGroup(Memo.InsertRelOp(op, CardinalityModelOptions.New(170)));

        private static CatalogStatisticsInfo Statistics(IReadOnlyList<CatalogHistogramStep> steps, long rows) =>
            new(
                "s",
                NoRecompute: false,
                IsAutoCreated: false,
                KeyColumnsRaw: ["K"],
                Properties: new CatalogStatisticsProperties(Rows: rows, RowsSampled: rows, Steps: steps.Count, UnfilteredRows: rows, ModificationCounter: 0),
                HistogramStepsRaw: steps);

        private static CatalogHistogramStep Step(int key, double equalRows) =>
            new(key, key.ToString(System.Globalization.CultureInfo.InvariantCulture), 0.0, equalRows, 0.0, 0.0);
    }
}
