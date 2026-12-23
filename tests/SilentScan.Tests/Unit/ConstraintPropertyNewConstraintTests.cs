using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public class ConstraintPropertyNewConstraintTests
{
    private const int Less = 1;

    private const int Equal = 2;

    private const int NullSafeEqual = 0x42;

    private const int NullSafeNotEqual = 0x25;

    private static readonly ColRefId A = new(0);

    private static readonly ColRefId B = new(1);

    private static readonly ColRefId Outer = new(5);

    private static readonly SqlType IntType = new(SqlTypeCategory.Int);

    private static readonly ScalarOp P = new ScaParam("@p", IntType);

    private static ScaConst Int(int value) => new(value, IntType, IsNull: false);

    private static ColRefTable Columns()
    {
        var table = new ColRefTable();
        table.AllocateComputed("a", IntType, isNullable: true);
        table.AllocateComputed("b", IntType, isNullable: true);
        return table;
    }

    private static ScaComp Eq(ColRefId column, ScalarOp value, bool nullSafe = false) =>
        new(ComparisonOperator.Equal, new ScaColRef(column), value, nullSafe);

    private static ScaComp Differs(ColRefId column, ScalarOp value) =>
        new(ComparisonOperator.NotEqual, new ScaColRef(column), value, IsNullSafe: true);

    private static ScaLogical And(params ScalarOp[] children) => new(LogicalBoolOp.And, EquatableList.From(children));

    private static ScaLogical Or(params ScalarOp[] children) => new(LogicalBoolOp.Or, EquatableList.From(children));

    private static ScaComp PlusOneIsPositive(ColRefId column) =>
        new(ComparisonOperator.GreaterThan, new ScaArithmetic("Add", new ScaColRef(column), Int(1)), Int(0));

    private static ScaIsNull IsNull(ColRefId column) => new(new ScaColRef(column), IsNotNull: false);

    private static ConstraintProperty Extract(ScalarOp predicate) =>
        ConstraintProperty.ExtractFromScalar(predicate, predicate.UsedColRefs(), colRefs: Columns());

    private static string Describe(ConstraintDomain domain)
    {
        var parts = domain.Intervals.Select(i =>
            (i.Low.IsNegativeInfinity ? "(-inf" : (i.Low.IsInclusive ? "[" : "(") + i.Low.NumericValue)
            + ","
            + (i.High.IsPositiveInfinity ? "inf)" : i.High.NumericValue + (i.High.IsInclusive ? "]" : ")")));
        return string.Join(" ", parts) + (domain.AllowsNull ? " null" : string.Empty);
    }

    [Fact]
    public void A_null_safe_equality_is_recorded_without_removing_null()
    {
        var property = Extract(Eq(A, P, nullSafe: true));

        Assert.Equal(NullSafeEqual, Assert.Single(property.Comparisons[A]).Mask);
        Assert.True(property.GetDomain(A).AllowsNull);
        Assert.True(property.IsConstant(A));
    }

    [Fact]
    public void A_null_safe_inequality_is_recorded_and_is_not_constant()
    {
        var property = Extract(Differs(A, P));

        Assert.Equal(NullSafeNotEqual, Assert.Single(property.Comparisons[A]).Mask);
        Assert.True(property.GetDomain(A).AllowsNull);
        Assert.False(property.IsConstant(A));
    }

    [Fact]
    public void Operator_codes_of_one_expression_are_intersected()
    {
        var both = Extract(And(Eq(A, P), Eq(A, P, nullSafe: true)));

        Assert.Equal(Equal, Assert.Single(both.Comparisons[A]).Mask);
        Assert.True(Extract(And(Eq(A, P), Differs(A, P))).IsContradiction);
        Assert.True(Extract(And(Eq(A, P, nullSafe: true), Differs(A, P))).IsContradiction);
    }

    [Fact]
    public void A_constant_on_the_left_is_commuted()
    {
        var less = Extract(new ScaComp(ComparisonOperator.GreaterThan, P, new ScaColRef(A)));
        var nullSafe = Extract(new ScaComp(ComparisonOperator.Equal, P, new ScaColRef(A), IsNullSafe: true));

        Assert.Equal(Less, Assert.Single(less.Comparisons[A]).Mask);
        Assert.Equal(NullSafeEqual, Assert.Single(nullSafe.Comparisons[A]).Mask);
    }

    [Fact]
    public void Columns_with_the_same_operator_and_expression_become_equivalent()
    {
        var sameOperator = Extract(And(Eq(A, P, nullSafe: true), Eq(B, P, nullSafe: true), Eq(A, Int(5))));
        var differentOperator = Extract(And(Eq(A, P), Eq(B, P, nullSafe: true), Eq(A, Int(5))));

        Assert.Equal("[5,5]", Describe(sameOperator.GetDomain(B)));
        Assert.False(differentOperator.Domains.ContainsKey(B));
    }

    [Fact]
    public void A_null_safe_comparison_is_extracted_as_null_safe()
    {
        var comparison = Assert.Single(Extract(Eq(A, P, nullSafe: true)).ExtractConstantComparisons(ColRefEquivalenceClasses.Empty));

        Assert.Equal(Eq(A, P, nullSafe: true), comparison);
    }

    [Fact]
    public void A_column_the_predicate_rejects_null_for_is_not_null_without_an_interval()
    {
        var property = Extract(PlusOneIsPositive(A));

        Assert.False(property.GetDomain(A).AllowsNull);
        Assert.False(property.Domains.ContainsKey(A));
        Assert.True(Extract(And(PlusOneIsPositive(A), IsNull(A))).IsContradiction);
        Assert.False(Extract(And(Or(PlusOneIsPositive(A), PlusOneIsPositive(B)), IsNull(A))).IsContradiction);
    }

    [Fact]
    public void Not_null_columns_conflict_with_only_null_in_either_order()
    {
        var notNull = ConstraintProperty.Empty.AndNotNullColumns(ColRefSet.Singleton(A));
        var onlyNull = ConstraintProperty.Empty.Constrain(A, ConstraintDomain.NullOnly);

        Assert.True(notNull.Intersect(onlyNull).IsContradiction);
        Assert.True(onlyNull.Intersect(notNull).IsContradiction);
        Assert.True(notNull.Constrain(A, ConstraintDomain.NullOnly).IsContradiction);
        Assert.True(onlyNull.AndNotNullColumns(ColRefSet.Singleton(A)).IsContradiction);
    }

    [Fact]
    public void Not_null_spreads_over_the_equivalence_class()
    {
        var property = ConstraintProperty.Empty
            .AndNotNullColumns(ColRefSet.Singleton(A))
            .PropagateEquivalences(ColRefEquivalenceClasses.Empty.AddEquality(A, B));

        Assert.True(property.IsNotNull(B));
        Assert.False(property.Domains.ContainsKey(B));
    }

    [Fact]
    public void A_union_keeps_not_null_only_when_both_sides_reject_null()
    {
        var rejected = ConstraintProperty.Empty.AndNotNullColumns(ColRefSet.Singleton(A));
        var constrained = ConstraintProperty.Empty.Constrain(A, ConstraintDomain.NotNull);

        Assert.True(rejected.Union(constrained).IsNotNull(A));
        Assert.False(rejected.Union(ConstraintProperty.Empty).IsNotNull(A));
    }

    [Fact]
    public void Not_null_and_constant_columns_follow_remap_and_filtering()
    {
        var property = ConstraintProperty.Empty
            .AndNotNullColumns(ColRefSet.Singleton(A))
            .AndConstantColumns(ColRefSet.Singleton(A));

        var parent = property.Remap([A], [B]);

        Assert.True(parent.IsNotNull(B));
        Assert.True(parent.IsConstant(B));
        Assert.False(property.Remove(ColRefSet.Singleton(A)).IsNotNull(A));
        Assert.False(property.Remove(ColRefSet.Singleton(A)).IsConstant(A));
        Assert.True(property.KeepOnly(ColRefSet.Singleton(A)).IsConstant(A));
    }

    [Fact]
    public void Constant_columns_make_their_class_constant()
    {
        var property = ConstraintProperty.Empty.AndConstantColumns(ColRefSet.Singleton(A));
        var classes = ColRefEquivalenceClasses.Empty.AddEquality(A, B);

        Assert.True(property.IsConstant(A));
        Assert.True(property.IsConstant(B, classes));
        Assert.False(property.IsConstant(B));
        Assert.True(ConstraintProperty.Empty.Intersect(property).IsConstant(A));
        Assert.False(property.Union(ConstraintProperty.Empty).IsConstant(A));
        Assert.True(ConstraintProperty.Contradiction.AndConstantColumns(ColRefSet.Singleton(A)).IsContradiction);
    }

    [Fact]
    public void A_disjunction_over_unrelated_columns_gives_no_interval()
    {
        var disjunction = Or(And(Eq(A, Int(1)), Eq(B, Int(2))), And(Eq(A, Int(3)), Eq(B, Int(4))));

        var property = Extract(disjunction);

        Assert.False(property.Domains.ContainsKey(A));
        Assert.False(Extract(And(disjunction, Eq(A, Int(5)))).IsContradiction);
    }

    [Fact]
    public void A_disjunction_inside_one_equivalence_class_constrains_the_class()
    {
        var property = Extract(And(Eq(A, new ScaColRef(B)), Or(Eq(A, Int(1)), Eq(B, Int(2)))));

        Assert.Equal("[1,1] [2,2]", Describe(property.GetDomain(A)));
        Assert.Equal("[1,1] [2,2]", Describe(property.GetDomain(B)));
        Assert.True(Extract(And(Eq(A, new ScaColRef(B)), Or(Eq(A, Int(1)), Eq(B, Int(2))), Eq(A, Int(5)))).IsContradiction);
    }

    [Fact]
    public void Removing_outer_comparisons_returns_them_as_predicates()
    {
        var outer = new ScaColRef(Outer);
        var property = ConstraintProperty.Empty
            .AndComparison(B, outer, Equal)
            .AndComparison(A, P, Less)
            .AndConstantColumns(ColRefSet.Singleton(A));
        var classes = ColRefEquivalenceClasses.Empty.AddEquality(A, B);

        var predicate = property.RemoveOuter(ColRefSet.Singleton(Outer), classes, out var remaining);

        Assert.Equal(Eq(A, outer), predicate);
        Assert.False(remaining.Comparisons.ContainsKey(B));
        Assert.Equal(Less, Assert.Single(remaining.Comparisons[A]).Mask);
        Assert.False(remaining.IsConstant(A, classes));
    }

    [Fact]
    public void Removing_outer_comparisons_keeps_interval_constants_and_returns_true_when_none()
    {
        var property = ConstraintProperty.Empty.Constrain(A, ConstraintDomain.FromEquals(5)).AndComparison(A, P, Less);

        var predicate = property.RemoveOuter(ColRefSet.Singleton(Outer), ColRefEquivalenceClasses.Empty, out var remaining);
        var contradiction = ConstraintProperty.Contradiction.RemoveOuter(
            ColRefSet.Singleton(Outer), ColRefEquivalenceClasses.Empty, out var stillContradiction);

        Assert.Equal(new ScaConst(true, null, IsNull: false), predicate);
        Assert.True(remaining.IsConstant(A));
        Assert.True(remaining.Comparisons.ContainsKey(A));
        Assert.Equal(new ScaConst(true, null, IsNull: false), contradiction);
        Assert.True(stillContradiction.IsContradiction);
    }

    [Fact]
    public void A_single_value_that_is_not_null_by_the_column_set_is_merged()
    {
        var property = ConstraintProperty.Empty
            .Constrain(A, ConstraintDomain.FromEquals(5).Union(ConstraintDomain.NullOnly))
            .AndNotNullColumns(ColRefSet.Singleton(A))
            .Constrain(B, ConstraintDomain.FromEquals(5))
            .AndComparison(A, P, Less);

        var merged = property.PropagateEquivalences(null, Columns());

        Assert.True(merged.Comparisons.ContainsKey(B));
    }

    [Theory]
    [InlineData(0, true, "(-inf,10) null")]
    [InlineData(1, true, "[10,20)")]
    [InlineData(2, true, "[20,inf)")]
    [InlineData(0, false, "(-inf,10] null")]
    [InlineData(1, false, "(10,20]")]
    [InlineData(2, false, "(20,inf)")]
    public void Partition_interval_of_each_ordinal(int partition, bool rangeRight, string expected)
    {
        var result = ConstraintProperty.FromPartitionOrdinal(partition, [10, 20], rangeRight);

        Assert.Equal(partition != 0, result.IsNotNull);
        Assert.True(result.HasIntervals);
        Assert.Equal(expected, Describe(result.ToDomain()));
    }

    [Theory]
    [InlineData(0, true, true, "")]
    [InlineData(1, true, false, "(-inf,10) null")]
    [InlineData(0, false, false, " null")]
    [InlineData(1, false, true, "(-inf,10]")]
    public void Partition_next_to_a_null_boundary(int partition, bool rangeRight, bool notNull, string expected)
    {
        var result = ConstraintProperty.FromPartitionOrdinal(partition, [null, 10], rangeRight);

        Assert.Equal(notNull, result.IsNotNull);
        Assert.True(result.HasIntervals);
        Assert.Equal(expected, Describe(result.ToDomain()));
    }

    [Theory]
    [InlineData(new int[0], 0, true, false)]
    [InlineData(new[] { 10 }, 3, true, true)]
    public void Partition_without_bounds(int[] boundaries, int partition, bool rangeRight, bool notNull)
    {
        var result = ConstraintProperty.FromPartitionOrdinal(partition, boundaries.Cast<object?>().ToList(), rangeRight);

        Assert.False(result.HasIntervals);
        Assert.Equal(notNull, result.IsNotNull);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void Partition_after_a_lone_null_boundary(bool rangeRight, bool notNull)
    {
        var result = ConstraintProperty.FromPartitionOrdinal(1, [null], rangeRight);

        Assert.False(result.HasIntervals);
        Assert.Equal(notNull, result.IsNotNull);
    }
}
