using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class CollectionDistinctCountTests
{
    private static readonly CardinalityModelOptions Options = CardinalityModelOptions.New(170);
    private static readonly ColRefId A = new(1);
    private static readonly ColRefId B = new(2);
    private static readonly ColRefId C = new(3);
    private static readonly ColRefId D = new(4);
    private static readonly IReadOnlyDictionary<ColRefId, double> None = new Dictionary<ColRefId, double>();

    private static ColRefSet Set(params ColRefId[] ids) => ColRefSet.From(ids);

    private static MultiColumnStatistics Multi(double distinct, params ColRefId[] ids) => new(Set(ids), distinct);

    private static LeafDistinctSide Leaf(
        double cardinality,
        IReadOnlyList<MultiColumnStatistics> multi,
        Dictionary<ColRefId, double?>? singles = null,
        ColRefSet? columns = null) => new(
            cardinality,
            columns ?? Set(A, B, C, D),
            multi,
            column => singles is not null && singles.ContainsKey(column),
            (column, _) => singles is not null && singles.TryGetValue(column, out var value) ? value : null);

    [Theory]
    [InlineData(true, 0.5, 0.5)]
    [InlineData(false, 0.5, 1.0)]
    [InlineData(true, 100.0, 1.0)]
    public void TrivialPlanCountsOneAndIsCappedOnlyUnderTheContext(bool useContext, double cardinality, double expected)
    {
        var actual = CardUtilSql12.CardDistinct(DistinctPlanKind.Trivial, useContext, cardinality, () => 7.0, () => 9.0);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void UniqueKeyPlanUsesCardForColumns() =>
        Assert.Equal(7.0, CardUtilSql12.CardDistinct(DistinctPlanKind.UniqueKey, true, 3.0, () => 7.0, () => 9.0));

    [Fact]
    public void PositiveCollectionValueIsNotRepaired() =>
        Assert.Equal(9.0, CardUtilSql12.CardDistinct(DistinctPlanKind.Collection, true, 3.0, () => 7.0, () => 9.0));

    [Theory]
    [InlineData(true, 0.25, 7.0, 0.25)]
    [InlineData(false, 0.25, 7.0, 1.0)]
    [InlineData(true, 100.0, 0.5, 0.5)]
    public void EmptyCollectionValueTakesCardForColumnsUpToOne(bool useContext, double cardinality, double forColumns, double expected) =>
        Assert.Equal(expected, CardUtilSql12.CardDistinct(DistinctPlanKind.Collection, useContext, cardinality, () => forColumns, () => 0.0));

    [Fact]
    public void ExactStatisticsAreChosenAlone()
    {
        var (chosen, uncovered) = CardUtilSql12.ChooseMultiColumn([Multi(5, A), Multi(9, A, B)], Set(A, B));
        Assert.Equal(9.0, Assert.Single(chosen).DistinctCount);
        Assert.True(uncovered.IsEmpty);
    }

    [Fact]
    public void WidestSubsetsAreChosenGreedily()
    {
        var (chosen, uncovered) = CardUtilSql12.ChooseMultiColumn(
            [Multi(2, A, B), Multi(3, C, D), Multi(4, A, B, C)],
            Set(A, B, C, D));
        Assert.Equal(4.0, Assert.Single(chosen).DistinctCount);
        Assert.Equal(Set(D), uncovered);
    }

    [Fact]
    public void OverlappingStatisticsOfEqualWidthAndDifferentDensityAreNotModelled() =>
        Assert.Throws<UnmodeledEstimateException>(() => CardUtilSql12.ChooseMultiColumn([Multi(5, A, B), Multi(7, B, C)], Set(A, B, C)));

    [Fact]
    public void OverlappingStatisticsWithTheSameDensityKeepTheFirst()
    {
        var (chosen, uncovered) = CardUtilSql12.ChooseMultiColumn([Multi(5, A, B), Multi(5, B, C)], Set(A, B, C));
        Assert.Equal(Set(A, B), Assert.Single(chosen).Columns);
        Assert.Equal(Set(C), uncovered);
    }

    [Fact]
    public void UncoveredColumnsSplitIntoSinglesAndGuesses()
    {
        var side = Leaf(1000, [Multi(10, A, B)], new() { [C] = 3 });
        var plan = CardUtilSql12.PlanCollectionDistinct(side, Set(A, B, C, D), 0)!;
        Assert.Equal(Set(A, B), Assert.Single(plan.MultiColumn).Columns);
        Assert.Equal(C, Assert.Single(plan.SingleColumns));
        Assert.Equal(1, plan.GuessedColumns);
        Assert.Null(plan.Superset);
    }

    [Fact]
    public void ColumnsOutsideTheStatisticsAreCoveredAndNotCounted()
    {
        var side = Leaf(1000, [], new() { [A] = 3 }, Set(A));
        var plan = CardUtilSql12.PlanCollectionDistinct(side, Set(A, B), 0)!;
        Assert.Equal(Set(A, B), plan.Covered);
        Assert.Equal(A, Assert.Single(plan.SingleColumns));
        Assert.Equal(0, plan.GuessedColumns);
    }

    [Fact]
    public void RequiredSingleCoverRejectsAPartialCover()
    {
        var side = Leaf(1000, [Multi(10, A, B)]);
        Assert.Null(CardUtilSql12.PlanCollectionDistinct(side, Set(A, B, C), CardUtilSql12.DistinctRequireSingleCover));
        Assert.NotNull(CardUtilSql12.PlanCollectionDistinct(side, Set(A, B), CardUtilSql12.DistinctRequireSingleCover));
    }

    [Fact]
    public void RequiredStatisticsRejectsNoMultiColumnMatch() =>
        Assert.Null(CardUtilSql12.PlanCollectionDistinct(Leaf(1000, [], new() { [A] = 3 }), Set(A), CardUtilSql12.DistinctRequireStatistics));

    [Fact]
    public void RequiredStatisticsRejectsUncoveredColumnsUnlessPartialCoverIsAllowed()
    {
        var side = Leaf(1000, [Multi(10, A, B)]);
        Assert.Null(CardUtilSql12.PlanCollectionDistinct(side, Set(A, B, C), CardUtilSql12.DistinctRequireStatistics));
        var plan = CardUtilSql12.PlanCollectionDistinct(
            side,
            Set(A, B, C),
            CardUtilSql12.DistinctRequireStatistics | CardUtilSql12.DistinctAllowPartialCover)!;
        Assert.Equal(Set(A, B), plan.Covered);
        Assert.Empty(plan.SingleColumns);
        Assert.Equal(0, plan.GuessedColumns);
    }

    [Fact]
    public void SmallestWiderStatisticsBecomeTheSuperset()
    {
        var side = Leaf(1000, [Multi(50, A, B, C), Multi(30, A, B, D), Multi(30, A, B, C, D)], new() { [A] = 10, [B] = 20 });
        var plan = CardUtilSql12.PlanCollectionDistinct(side, Set(A, B), 0)!;
        Assert.Equal(Set(A, B, D), plan.Superset!.Columns);
    }

    [Fact]
    public void MultiColumnDistinctIsItsStatisticsValueOnTheWholeTable()
    {
        var side = Leaf(1000, [Multi(40, A, B)]);
        var plan = CardUtilSql12.PlanCollectionDistinct(side, Set(A, B), 0)!;
        Assert.Equal(40.0, CardUtilSql12.CollectionDistinct(side, plan, 1.0, None, Options), 9);
    }

    [Fact]
    public void RowsBelowOneFloorTheMultiColumnValueAtTheRows()
    {
        var side = Leaf(1000, [Multi(1000, A, B)]);
        var plan = CardUtilSql12.PlanCollectionDistinct(side, Set(A, B), 0)!;
        Assert.Equal(0.01, CardUtilSql12.CollectionDistinct(side, plan, 0.00001, None, Options), 12);
    }

    [Fact]
    public void RestrictionScalesTheMultiColumnValueByTheRestrictedColumnShare()
    {
        var side = Leaf(1000, [Multi(100, A, B)], new() { [A] = 50 });
        var plan = CardUtilSql12.PlanCollectionDistinct(side, Set(A, B), 0)!;
        var restrictions = new Dictionary<ColRefId, double> { [A] = 5 };
        Assert.Equal(10.0, CardUtilSql12.CollectionDistinct(side, plan, 1.0, restrictions, Options), 9);
    }

    [Fact]
    public void RestrictedSingleColumnUsesTheRestriction()
    {
        var side = Leaf(1000, [], new() { [A] = 50 });
        var plan = CardUtilSql12.PlanCollectionDistinct(side, Set(A), 0)!;
        var restrictions = new Dictionary<ColRefId, double> { [A] = 5 };
        Assert.Equal(5.0, CardUtilSql12.CollectionDistinct(side, plan, 1.0, restrictions, Options), 9);
    }

    [Fact]
    public void ColumnsWithoutAValueAreGuessedTogether()
    {
        var side = Leaf(10000, [], new() { [A] = null });
        var plan = CardUtilSql12.PlanCollectionDistinct(side, Set(A, B), 0)!;
        Assert.Equal(1000.0, CardUtilSql12.CollectionDistinct(side, plan, 1.0, None, Options), 6);
    }

    [Fact]
    public void SupersetDistinctCapsTheCombinedValue()
    {
        var side = Leaf(1000, [Multi(30, A, B, C)], new() { [A] = 10, [B] = 20 });
        var plan = CardUtilSql12.PlanCollectionDistinct(side, Set(A, B), 0)!;
        Assert.Equal(30.0, CardUtilSql12.CollectionDistinct(side, plan, 1.0, None, Options), 9);
    }

    [Fact]
    public void SupersetDoesNotCapASingleCoveredColumn()
    {
        var side = Leaf(1000, [Multi(3, A, B)], new() { [A] = 10 });
        var plan = CardUtilSql12.PlanCollectionDistinct(side, Set(A), 0)!;
        Assert.NotNull(plan.Superset);
        Assert.Equal(10.0, CardUtilSql12.CollectionDistinct(side, plan, 1.0, None, Options), 9);
    }

    private static FilteredDistinctSide Filtered(
        LeafDistinctSide child,
        double cardinality,
        ColRefSet local,
        double? localSelectivity = 0.2,
        double? distinct = 5.0) => new(child, cardinality, local, _ => localSelectivity, (_, _) => distinct);

    [Fact]
    public void LocalSelectivitiesMultiplyOverTheRequestedFilteredColumns()
    {
        var side = Filtered(Leaf(1000, []), 100, Set(A, B));
        Assert.Equal(0.04, CardUtilSql12.ProbSelectivityForColumns(side, Set(A, B, C)), 12);
        Assert.Equal(1.0, CardUtilSql12.ProbSelectivityForColumns(side, Set(C)), 12);
        Assert.Equal(1.0, CardUtilSql12.ProbSelectivityForColumns(Filtered(Leaf(1000, []), 100, Set(A), null), Set(A)), 12);
    }

    [Theory]
    [InlineData(true, 100.0, 0.2, 100.0)]
    [InlineData(false, 100.0, 0.2, 200.0)]
    [InlineData(false, 500.0, 0.2, 500.0)]
    [InlineData(false, 0.0, 0.0001, 1.0)]
    public void FilterCardForColumnsUsesTheLargerOfTheTwoRatiosWithoutTheContext(bool useContext, double own, double local, double expected)
    {
        var side = Filtered(Leaf(1000, []), own, Set(A), local);
        Assert.Equal(expected, CardUtilSql12.FilterCardForColumns(side, Set(A), useContext), 9);
    }

    [Fact]
    public void FilteredPlanPrefersOneStatisticsCoveringEveryColumn()
    {
        var side = Filtered(Leaf(1000, [Multi(200, A, B)], new() { [B] = 40 }), 100, Set(A));
        var plan = CardUtilSql12.PlanFilteredDistinct(side, Set(A, B), 0)!;
        Assert.Equal(Set(A), plan.HistogramColumns);
        Assert.Null(plan.ChildPlan);
        Assert.Equal(Set(A, B), plan.RelationPlan!.Covered);
    }

    [Fact]
    public void FilteredPlanSplitsFilteredAndOtherColumnsWithoutCoveringStatistics()
    {
        var side = Filtered(Leaf(1000, [], new() { [B] = 40 }), 100, Set(A));
        var plan = CardUtilSql12.PlanFilteredDistinct(side, Set(A, B), 0)!;
        Assert.Equal(Set(A), plan.HistogramColumns);
        Assert.Equal(B, Assert.Single(plan.ChildPlan!.SingleColumns));
        Assert.Null(plan.RelationPlan);
        Assert.Equal(Set(A, B), plan.Covered);
    }

    [Fact]
    public void FilteredPlanWithoutLocalColumnsOnlyHasTheChildPlan()
    {
        var side = Filtered(Leaf(1000, [], new() { [B] = 40 }), 100, ColRefSet.Empty);
        var plan = CardUtilSql12.PlanFilteredDistinct(side, Set(B), 0)!;
        Assert.True(plan.HistogramColumns.IsEmpty);
        Assert.NotNull(plan.ChildPlan);
    }

    [Fact]
    public void FilteredPlanRequiringStatisticsDropsColumnsWithoutThem()
    {
        var side = Filtered(Leaf(1000, []), 100, Set(A));
        Assert.Null(CardUtilSql12.PlanFilteredDistinct(side, Set(A), CardUtilSql12.DistinctRequireStatistics));
    }

    [Fact]
    public void FilteredPlanRequiringASingleCoverRejectsSeveralUncoveredFilteredColumns()
    {
        var side = Filtered(Leaf(1000, []), 100, Set(A, B));
        Assert.Null(CardUtilSql12.PlanFilteredDistinct(side, Set(A, B), CardUtilSql12.DistinctRequireSingleCover));
        Assert.NotNull(CardUtilSql12.PlanFilteredDistinct(Filtered(Leaf(1000, []), 100, Set(A)), Set(A), CardUtilSql12.DistinctRequireSingleCover));
    }

    [Fact]
    public void FilteredPlanRequiringASingleCoverRejectsAMixOfFilteredAndOtherColumns()
    {
        var side = Filtered(Leaf(1000, [Multi(40, B, C)]), 100, Set(A));
        Assert.Null(CardUtilSql12.PlanFilteredDistinct(side, Set(A, B, C), CardUtilSql12.DistinctRequireSingleCover));
    }

    [Fact]
    public void FilteredDistinctCombinesTheChildValueWithTheFilteredHistogramValues()
    {
        var side = Filtered(Leaf(1000, [], new() { [B] = 40 }), 100, Set(A));
        var plan = CardUtilSql12.PlanFilteredDistinct(side, Set(A, B), 0)!;
        var expected = GroupByAndTopCardinalityEstimator.CombineDistinctCounts(100, [40, 5], Options);
        Assert.Equal(expected, CardUtilSql12.FilteredDistinct(side, plan, Set(A, B), true, Options), 9);
    }

    [Fact]
    public void FilteredHistogramValueIsFlooredAtOneRowAndTheContextFlagReachesTheHistogram()
    {
        bool? seen = null;
        var side = new FilteredDistinctSide(Leaf(1000, []), 100, Set(A), _ => 0.2, (_, useContext) =>
        {
            seen = useContext;
            return 0.25;
        });
        var plan = new FilteredDistinctPlan(Set(A), null, null, Set(A));
        Assert.Equal(1.0, CardUtilSql12.FilteredDistinct(side, plan, Set(A), false, Options), 9);
        Assert.False(seen);
    }

    [Fact]
    public void FilteredColumnWithoutAHistogramIsGuessed()
    {
        var side = Filtered(Leaf(10000, []), 100, Set(A), 0.2, null);
        var plan = new FilteredDistinctPlan(Set(A), null, null, Set(A));
        Assert.Equal(10.0, CardUtilSql12.FilteredDistinct(side, plan, Set(A), true, Options), 9);
    }

    [Fact]
    public void RelationPlanReceivesTheFilteredValuesAndTheSelectivityWithoutTheLocalPart()
    {
        var child = Leaf(1000, [Multi(200, A, B)], new() { [A] = 50 });
        var side = Filtered(child, 100, Set(A));
        var plan = CardUtilSql12.PlanFilteredDistinct(side, Set(A, B), 0)!;
        var lookup = CardUtilSql12.CardDistinctMunged(1000, 200, 5, 500);
        var expected = GroupByAndTopCardinalityEstimator.CombineDistinctCounts(
            100,
            [GroupByAndTopCardinalityEstimator.CombineDistinctCounts(500, [lookup * (5.0 / 50.0)], Options)],
            Options);
        Assert.Equal(expected, CardUtilSql12.FilteredDistinct(side, plan, Set(A, B), true, Options), 9);
    }
}
