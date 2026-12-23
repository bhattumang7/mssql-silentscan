using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public class ConstraintPropertyConstantSetTests
{
    private const int Less = 1;

    private const int Equal = 2;

    private static readonly ColRefId A = new(0);

    private static readonly ColRefId B = new(1);

    private static readonly ScalarOp P = new ScaParam("@p", null);

    private static readonly SqlType IntType = new(SqlTypeCategory.Int);

    private static ConstraintDomain EveryValue() =>
        ConstraintDomain.FromComparison(ComparisonOperator.LessThan, 5)
            .Union(ConstraintDomain.FromComparison(ComparisonOperator.GreaterThanOrEqual, 5));

    private static ColRefTable Columns(SqlType first, SqlType second)
    {
        var table = new ColRefTable();
        table.AllocateComputed("a", first, isNullable: true);
        table.AllocateComputed("b", second, isNullable: true);
        return table;
    }

    private static TranslatedView Translate(ConstraintProperty property, ColRefEquivalenceClasses? classes = null)
    {
        var result = property.TranslateIntervalsForCardinality(classes ?? ColRefEquivalenceClasses.Empty);
        return new TranslatedView(
            result.IsContradiction,
            result.Columns.ToDictionary(c => c.Key, c => (c.Value.IsNullable, c.Value.Bounds?.Count)));
    }

    private sealed record TranslatedView(
        bool IsContradiction,
        Dictionary<ColRefId, (bool IsNullable, int? Bounds)> Columns);

    [Fact]
    public void An_interval_holding_every_value_translates_to_an_empty_bound_list()
    {
        var view = Translate(ConstraintProperty.Empty.Constrain(A, EveryValue()));

        Assert.False(view.IsContradiction);
        Assert.Equal((false, 0), view.Columns[A]);
    }

    [Fact]
    public void A_nullable_interval_holding_every_value_is_kept()
    {
        var view = Translate(ConstraintProperty.Empty.Constrain(A, EveryValue().Union(ConstraintDomain.NullOnly)));

        Assert.False(view.IsContradiction);
        Assert.Equal((true, 0), view.Columns[A]);
    }

    [Fact]
    public void A_not_null_column_without_an_interval_has_no_entry()
    {
        var view = Translate(ConstraintProperty.Empty.AndNotNullable(A));

        Assert.False(view.IsContradiction);
        Assert.Empty(view.Columns);
    }

    [Fact]
    public void A_not_null_set_without_an_interval_is_a_contradiction_for_cardinality()
    {
        var view = Translate(
            ConstraintProperty.Empty.AndNotNullable(A),
            ColRefEquivalenceClasses.Empty.AddEquality(A, B));

        Assert.True(view.IsContradiction);
        Assert.Equal((false, null), view.Columns[A]);
        Assert.Equal((false, null), view.Columns[B]);
    }

    [Fact]
    public void A_column_that_is_only_null_translates_to_a_missing_bound_list()
    {
        var view = Translate(ConstraintProperty.Empty.Constrain(A, ConstraintDomain.NullOnly));

        Assert.False(view.IsContradiction);
        Assert.Equal((true, null), view.Columns[A]);
    }

    [Fact]
    public void View_representation_gives_every_not_null_column_an_interval()
    {
        var view = Translate(ConstraintProperty.Empty.AndNotNullable(A).BlowUpForViewRepresentation());

        Assert.False(view.IsContradiction);
        Assert.Equal((false, 0), view.Columns[A]);
    }

    [Fact]
    public void Interval_objects_follow_intersection_union_and_complement()
    {
        Assert.True(EveryValue().Intersect(ConstraintDomain.NotNull).HasIntervalObject);
        Assert.True(ConstraintDomain.NotNull.Intersect(EveryValue()).HasIntervalObject);
        Assert.False(EveryValue().Union(ConstraintDomain.NotNull).HasIntervalObject);
        Assert.False(ConstraintDomain.NotNull.Union(ConstraintDomain.NotNull).HasIntervalObject);
        Assert.True(ConstraintDomain.FromEquals(1).Union(ConstraintDomain.NullOnly).HasIntervalObject);
        Assert.Empty(EveryValue().ComplementWithoutNull().Intervals);
    }

    [Fact]
    public void Null_safe_not_equal_keeps_every_value_that_differs()
    {
        var againstNull = ConstraintDomain.FromComparison(ComparisonOperator.NotEqual, null, isNullSafe: true);
        var againstValue = ConstraintDomain.FromComparison(ComparisonOperator.NotEqual, 5, isNullSafe: true);

        Assert.False(againstNull.AllowsNull);
        Assert.False(againstNull.HasIntervalObject);
        Assert.Single(againstNull.Intervals);
        Assert.True(againstValue.AllowsNull);
        Assert.Equal(2, againstValue.Intervals.Count);
    }

    [Fact]
    public void Not_between_an_empty_range_is_an_interval_holding_every_value()
    {
        var negated = ConstraintDomain.FromBetween(10, 5, isNot: true);

        Assert.True(negated.HasIntervalObject);
        Assert.False(negated.AllowsNull);
        Assert.Single(negated.Intervals);
        Assert.True(ConstraintDomain.FromBetween(10, 5, isNot: false).IsContradiction);
    }

    [Fact]
    public void A_set_is_constant_for_one_not_null_value_or_only_null()
    {
        var single = ConstraintProperty.Empty.Constrain(A, ConstraintDomain.FromEquals(1));
        var nullable = ConstraintProperty.Empty.Constrain(A, ConstraintDomain.FromEquals(1).Union(ConstraintDomain.NullOnly));

        Assert.True(single.IsConstant(A));
        Assert.False(nullable.IsConstant(A));
        Assert.True(nullable.AndNotNullable(A).IsConstant(A));
        Assert.True(ConstraintProperty.Empty.Constrain(A, ConstraintDomain.NullOnly).IsConstant(A));
        Assert.False(ConstraintProperty.Empty.AndNotNullable(A).IsConstant(A));
        Assert.False(ConstraintProperty.Empty.Constrain(A, EveryValue()).IsConstant(A));
        Assert.False(ConstraintProperty.Contradiction.IsConstant(A));
    }

    [Fact]
    public void An_equality_comparison_makes_the_whole_set_constant()
    {
        var classes = ColRefEquivalenceClasses.Empty.AddEquality(A, B);

        Assert.True(ConstraintProperty.Empty.AndComparison(A, P, Equal).IsConstant(B, classes));
        Assert.False(ConstraintProperty.Empty.AndComparison(A, P, Equal).IsConstant(B));
        Assert.False(ConstraintProperty.Empty.AndComparison(A, P, Less).IsConstant(A));
    }

    [Fact]
    public void Sets_holding_the_same_constant_are_merged()
    {
        var property = ConstraintProperty.Empty
            .Constrain(A, ConstraintDomain.FromEquals(5))
            .Constrain(B, ConstraintDomain.FromEquals(5))
            .AndComparison(A, P, Less);

        var merged = property.PropagateEquivalences(null, Columns(IntType, IntType));

        Assert.Equal(Less, Assert.Single(merged.Comparisons[B]).Mask);
    }

    [Fact]
    public void Sets_holding_only_null_are_merged()
    {
        var property = ConstraintProperty.Empty
            .Constrain(A, ConstraintDomain.NullOnly)
            .Constrain(B, ConstraintDomain.NullOnly)
            .AndComparison(A, P, Less);

        var merged = property.PropagateEquivalences(null, Columns(IntType, IntType));

        Assert.True(merged.Comparisons.ContainsKey(B));
    }

    [Fact]
    public void Sets_with_different_constants_or_types_stay_apart()
    {
        var differentValues = ConstraintProperty.Empty
            .Constrain(A, ConstraintDomain.FromEquals(5))
            .Constrain(B, ConstraintDomain.FromEquals(6))
            .AndComparison(A, P, Less);
        var sameValues = ConstraintProperty.Empty
            .Constrain(A, ConstraintDomain.FromEquals(5))
            .Constrain(B, ConstraintDomain.FromEquals(5))
            .AndComparison(A, P, Less);

        Assert.False(differentValues.PropagateEquivalences(null, Columns(IntType, IntType)).Comparisons.ContainsKey(B));
        Assert.False(sameValues.PropagateEquivalences(null, Columns(IntType, new SqlType(SqlTypeCategory.BigInt))).Comparisons.ContainsKey(B));
        Assert.False(sameValues.PropagateEquivalences(null).Comparisons.ContainsKey(B));
    }

    [Fact]
    public void Null_safe_equality_between_columns_joins_their_sets()
    {
        var predicate = new ScaLogical(
            LogicalBoolOp.And,
            EquatableList.Of<ScalarOp>(
                new ScaComp(ComparisonOperator.Equal, new ScaColRef(A), new ScaColRef(B), IsNullSafe: true),
                new ScaComp(ComparisonOperator.Equal, new ScaColRef(A), new ScaConst(5, IntType, IsNull: false))));

        var property = ConstraintProperty.ExtractFromScalar(predicate, predicate.UsedColRefs(), colRefs: Columns(IntType, IntType));

        var domain = property.GetDomain(B);
        Assert.False(domain.AllowsNull);
        Assert.Equal(5m, Assert.Single(domain.Intervals).Low.NumericValue);
    }

    [Fact]
    public void A_null_predicate_is_a_contradiction()
    {
        Assert.True(ConstraintProperty.ExtractFromScalar(new ScaConst(null, null, IsNull: true), (new ScaConst(null, null, IsNull: true)).UsedColRefs()).IsContradiction);
    }

    [Fact]
    public void Keeping_and_removing_columns_filter_domains_and_comparisons()
    {
        var property = ConstraintProperty.Empty
            .Constrain(A, ConstraintDomain.FromEquals(1))
            .Constrain(B, ConstraintDomain.FromEquals(2))
            .AndComparison(A, P, Less)
            .AndComparison(B, P, Less);

        var kept = property.KeepOnly(ColRefSet.Singleton(A));
        var removed = property.Remove(ColRefSet.Singleton(A));

        Assert.Equal(A, Assert.Single(kept.Domains.Keys));
        Assert.Equal(A, Assert.Single(kept.Comparisons.Keys));
        Assert.Equal(B, Assert.Single(removed.Domains.Keys));
        Assert.Equal(B, Assert.Single(removed.Comparisons.Keys));
        Assert.True(ConstraintProperty.Contradiction.Remove(ColRefSet.Singleton(A)).IsContradiction);
    }
}
