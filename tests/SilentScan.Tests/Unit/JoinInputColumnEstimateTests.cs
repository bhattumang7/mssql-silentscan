using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class JoinInputColumnEstimateTests
{
    [Fact]
    public void AFilteredColumnThatPassesThroughAJoinKeepsTheHistogramOfItsFilteredInput()
    {
        var options = CardinalityModelOptions.New(170);
        var colRefs = new ColRefTable();
        var (tag, tagState) = Leaf(colRefs, Table("InputT", 10, 10, 10), "t", options);
        var (name, nameState) = Leaf(colRefs, Table("InputN", 1_000, 100, 100), "n", options);
        var (fact, factState) = Leaf(colRefs, Table("InputB", 100, 100, 100), "b", options);
        var (nameRows, filteredName) = SingleTableCeCalculator.EstimateSelect(nameState, AtMost(name.OutputCols[1], 90), colRefs, options);
        var (factRows, filteredFact) = SingleTableCeCalculator.EstimateSelect(factState, AtMost(fact.OutputCols[1], 90), colRefs, options);
        var first = new RelJoin(tag, name, JoinKind.Inner, EquatableList.Of(new JoinColPredicate(tag.OutputCols[0], name.OutputCols[0], ComparisonOperator.Equal)));
        var (firstRows, firstState) = JoinCeCalculator.EstimateJoin(tagState, filteredName, first, colRefs, options);
        var second = new RelJoin(first, fact, JoinKind.Inner, EquatableList.Of(new JoinColPredicate(name.OutputCols[1], fact.OutputCols[1], ComparisonOperator.Equal)));

        var (rows, _) = JoinCeCalculator.EstimateJoin(firstState, filteredFact, second, colRefs, options);

        Assert.Equal(900.0, nameRows, 3);
        Assert.Equal(90.0, factRows, 3);
        Assert.Equal(90.0, firstRows, 3);
        Assert.Equal(90.0, rows, 3);
    }

    [Fact]
    public void ALeftJoinOnAPlainColumnOfTheNullExtendedSideAddsItsUnmatchedRows()
    {
        var options = CardinalityModelOptions.New(170);
        var colRefs = new ColRefTable();
        var (preserved, preservedState) = Leaf(colRefs, Table("InputA", 1_000, 100, 10), "a", options);
        var (extended, extendedState) = Leaf(colRefs, Table("InputE", 100, 100, 10, 91), "d", options);
        var (last, lastState) = Leaf(colRefs, Table("InputC", 1_000, 100, 10), "c", options);
        var first = new RelJoin(preserved, extended, JoinKind.LeftOuter, EquatableList.Of(new JoinColPredicate(preserved.OutputCols[0], extended.OutputCols[0], ComparisonOperator.Equal)));
        var (firstRows, firstState) = JoinCeCalculator.EstimateJoin(preservedState, extendedState, first, colRefs, options);
        var second = new RelJoin(first, last, JoinKind.LeftOuter, EquatableList.Of(new JoinColPredicate(extended.OutputCols[1], last.OutputCols[0], ComparisonOperator.Equal)));

        var (rows, _) = JoinCeCalculator.EstimateJoin(firstState, lastState, second, colRefs, options);

        Assert.Equal(1_000.0, firstRows, 3);
        Assert.Equal(1_900.0, rows, 3);
    }

    [Fact]
    public void AnUnfilteredColumnThatPassesThroughAJoinKeepsTheHistogramOfItsInput()
    {
        var options = CardinalityModelOptions.New(170);
        var colRefs = new ColRefTable();
        var (preserved, preservedState) = Leaf(colRefs, Table("InputA", 1_000, 100, 10), "a", options);
        var (other, otherState) = Leaf(colRefs, Table("InputD", 100, 100, 10, 51), "d", options);
        var (last, lastState) = Leaf(colRefs, Table("InputC", 100, 100, 10), "c", options);
        var first = new RelJoin(preserved, other, JoinKind.Inner, EquatableList.Of(new JoinColPredicate(preserved.OutputCols[0], other.OutputCols[0], ComparisonOperator.Equal)));
        var (firstRows, firstState) = JoinCeCalculator.EstimateJoin(preservedState, otherState, first, colRefs, options);
        var second = new RelJoin(first, last, JoinKind.Inner, EquatableList.Of(new JoinColPredicate(other.OutputCols[1], last.OutputCols[0], ComparisonOperator.Equal)));

        var (rows, _) = JoinCeCalculator.EstimateJoin(firstState, lastState, second, colRefs, options);

        Assert.Equal(500.0, firstRows, 3);
        Assert.Equal(500.0, rows, 3);
    }

    [Fact]
    public void ADistinctOverASemiJoinPlansTheJoinCollection()
    {
        var options = CardinalityModelOptions.New(170);
        var colRefs = new ColRefTable();
        var (exposed, exposedState) = Leaf(colRefs, Table("InputA", 1_000, 100, 10), "a", options);
        var (hidden, hiddenState) = Leaf(colRefs, Table("InputE", 100, 100, 10, 91), "d", options);
        var semi = new RelJoin(exposed, hidden, JoinKind.LeftSemi, EquatableList.Of(new JoinColPredicate(exposed.OutputCols[0], hidden.OutputCols[0], ComparisonOperator.Equal)));
        var (rows, state) = JoinCeCalculator.EstimateJoin(exposedState, hiddenState, semi, colRefs, options);

        var (groups, _) = GroupByAndSetOpCeCalculator.EstimateGroupBy(state, [exposed.OutputCols[0], exposed.OutputCols[1]], false, options);

        Assert.Equal(100.0, rows, 3);
        Assert.InRange(groups, 66.951, 66.9515);
    }

    [Fact]
    public void AResidualThatSpansBothInputsLeavesAJoinCollectionWithoutEdges()
    {
        var options = CardinalityModelOptions.New(170);
        var colRefs = new ColRefTable();
        var (left, leftState) = Leaf(colRefs, Table("InputA", 1_000, 100, 10), "a", options);
        var (right, rightState) = Leaf(colRefs, Table("InputF", 100, 100, 10), "d", options);
        var type = new SqlType(SqlTypeCategory.Int);
        var residual = new ScaComp(ComparisonOperator.GreaterThan, new ScaArithmetic("+", new ScaColRef(right.OutputCols[1]), new ScaColRef(left.OutputCols[1])), new ScaConst(3, type, false));
        var join = new RelJoin(left, right, JoinKind.Inner, EquatableList.Of(new JoinColPredicate(left.OutputCols[0], right.OutputCols[0], ComparisonOperator.Equal)), residual);
        var (rows, state) = JoinCeCalculator.EstimateJoin(leftState, rightState, join, colRefs, options);

        var (groups, _) = GroupByAndSetOpCeCalculator.EstimateGroupBy(state, [left.OutputCols[0], right.OutputCols[1]], false, options);

        Assert.Equal(1_000.0, rows, 3);
        Assert.InRange(groups, 653.07, 653.075);
    }

    [Fact]
    public void TheSimpleJoinCalculatorsMultiplyByTheRedundantFilterAdjustment()
    {
        var simple = new SimpleJoinCalculator(JoinUtility.Inner, 10.0, 20.0) { RedundantFilterAdjustment = 2.0 };
        var distinct = new SimpleJoinWithDistinctCountsCalculator(JoinUtility.Inner, true, (side, _) => side == 0 ? 10.0 : 20.0) { RedundantFilterAdjustment = 2.0 };

        simple.TryCalculate(out var simpleProbability);
        distinct.TryCalculate(out var distinctProbability);

        Assert.Equal(0.2, simpleProbability, 9);
        Assert.Equal(0.1, distinctProbability, 9);
    }

    private static ScaComp AtMost(ColRefId column, int value) =>
        new(ComparisonOperator.LessThanOrEqual, new ScaColRef(column), new ScaConst(value, new SqlType(SqlTypeCategory.Int), false));

    private static (RelGet Get, EngineStatsState State) Leaf(ColRefTable colRefs, CatalogTable table, string alias, CardinalityModelOptions options)
    {
        var k = colRefs.AllocateBaseColumn(table, table.Columns[0], alias);
        var j = colRefs.AllocateBaseColumn(table, table.Columns[1], alias);
        var bindings = EquatableList.Of(new ColumnBinding("k", k), new ColumnBinding("j", j));
        return (new RelGet(table, alias, EquatableList.Of(k, j), bindings), EngineStatsState.FromTable(table, bindings, colRefs, null, options));
    }

    private static CatalogTable Table(string name, long rows, int keys, int values, int firstKey = 1)
    {
        var type = new SqlType(SqlTypeCategory.Int);
        return new CatalogTable(
            "dbo",
            name,
            CatalogTableKind.Table,
            [new CatalogColumn("k", type, false, false, false, false), new CatalogColumn("j", type, false, false, false, false)],
            [],
            "test.sql",
            1,
            Statistics:
            [
                new("ST_k", false, false, ["k"], HistogramStepsRaw: Steps(rows, keys, firstKey), DensityVectorRaw: [new CatalogDensityVectorEntry(["k"], 1.0 / keys, 4.0)]),
                new("ST_j", false, false, ["j"], HistogramStepsRaw: Steps(rows, values, 1), DensityVectorRaw: [new CatalogDensityVectorEntry(["j"], 1.0 / values, 4.0)]),
            ],
            RowCount: rows);
    }

    private static CatalogHistogramStep[] Steps(long rows, int values, int first) =>
        [.. Enumerable.Range(first, values).Select(v => new CatalogHistogramStep((long)v, null, 0.0, (double)rows / values, 0.0, 1.0))];
}
