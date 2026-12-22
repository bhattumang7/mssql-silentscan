using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public class ConstraintPropertyStepsTests
{
    private const int Less = 1;
    private const int Equal = 2;
    private const int LessOrEqual = 3;
    private const int Greater = 4;
    private const int NotEqual = 5;
    private const int GreaterOrEqual = 6;

    private static readonly ColRefId A = new(0);
    private static readonly ColRefId B = new(1);
    private static readonly ColRefId X = new(2);
    private static readonly ColRefId Y = new(3);
    private static readonly ColRefId Z = new(4);
    private static readonly ScalarOp P = new ScaParam("@p", null);

    private static ScaConst Int(int value) => new(value, null, IsNull: false);

    private static ScaConst Null() => new(null, null, IsNull: true);

    private static ScaConst Number(decimal value) => new(value, null, IsNull: false);

    private static ScaComp Compare(ComparisonOperator op, decimal value) => new(op, P, Number(value));

    private static ScaLogical And(params ScalarOp[] children) => new(LogicalBoolOp.And, EquatableList.From(children));

    private static ScaLogical Or(params ScalarOp[] children) => new(LogicalBoolOp.Or, EquatableList.From(children));

    private static ConstraintDomain Range(ComparisonOperator lowOp, int low, ComparisonOperator highOp, int high) =>
        ConstraintDomain.FromComparison(lowOp, low).Intersect(ConstraintDomain.FromComparison(highOp, high));

    private static string Describe(ConstraintDomain domain)
    {
        var parts = domain.Intervals.Select(i =>
            (i.Low.IsNegativeInfinity ? "(-inf" : (i.Low.IsInclusive ? "[" : "(") + i.Low.NumericValue)
            + ","
            + (i.High.IsPositiveInfinity ? "inf)" : i.High.NumericValue + (i.High.IsInclusive ? "]" : ")")));
        return string.Join(" ", parts) + (domain.AllowsNull ? " null" : string.Empty);
    }

    private static ScalarOp? Startup(ConstraintDomain domain, int mask) =>
        ConstraintProperty.Empty
            .Constrain(A, domain)
            .AndComparison(A, P, mask)
            .StartupPredicate(ColRefEquivalenceClasses.Empty);

    [Fact]
    public void Constraint_conjuncts_flatten_nested_and_and_keep_nested_true()
    {
        var first = new ScaComp(ComparisonOperator.Equal, new ScaColRef(A), Int(1));
        var second = new ScaComp(ComparisonOperator.Equal, new ScaColRef(B), Int(2));
        var truth = new ScaConst(true, null, IsNull: false);
        var output = new List<ScalarOp>();

        PredicateConjuncts.CollectConstraintConjuncts(And(And(first, truth), second), output);

        Assert.Equal([first, truth, second], output);
    }

    [Fact]
    public void Constraint_conjuncts_drop_only_a_root_true()
    {
        var output = new List<ScalarOp>();
        PredicateConjuncts.CollectConstraintConjuncts(new ScaConst(true, null, IsNull: false), output);
        Assert.Empty(output);

        var falsehood = new ScaConst(false, null, IsNull: false);
        PredicateConjuncts.CollectConstraintConjuncts(falsehood, output);
        Assert.Equal([falsehood], output);
    }

    [Fact]
    public void Parent_columns_of_one_child_column_are_equivalent()
    {
        var classes = ColRefEquivalenceClasses.Empty.AddParentEquivalences([A, B, A], [X, Y, Z]);

        Assert.True(classes.AreEquivalent(X, Z));
        Assert.False(classes.AreEquivalent(X, Y));
    }

    [Fact]
    public void Remap_gives_every_parent_of_a_child_column_its_constraint()
    {
        var child = ConstraintProperty.Empty.Constrain(A, ConstraintDomain.FromEquals(5));

        var parent = child.Remap([A, A], [X, Y]);

        Assert.Equal("[5,5]", Describe(parent.GetDomain(X)));
        Assert.Equal("[5,5]", Describe(parent.GetDomain(Y)));
    }

    [Fact]
    public void Not_null_follows_the_domain()
    {
        var property = ConstraintProperty.Empty.Constrain(A, ConstraintDomain.NotNull);

        Assert.True(property.IsNotNull(A));
        Assert.False(property.IsNotNull(B));
    }

    [Theory]
    [InlineData(new[] { 1, 2, 3 }, 0, "[1,1] [2,2] [3,3]", true)]
    [InlineData(new[] { 1, 1 }, 0, "[1,1]", false)]
    [InlineData(new[] { 1 }, 1, "[1,1] null", true)]
    [InlineData(new int[0], 1, " null", true)]
    [InlineData(new int[0], 2, " null", false)]
    [InlineData(new int[0], 0, "", true)]
    public void In_list_of_constants(int[] values, int nulls, string domain, bool exact)
    {
        var list = values.Select(v => (ScalarOp)Int(v)).Concat(Enumerable.Range(0, nulls).Select(_ => (ScalarOp)Null())).ToList();

        var property = ConstraintProperty.Empty.AndInList(A, list, null, out var isExact);

        Assert.Equal(exact, isExact);
        Assert.Equal(domain, Describe(property.GetDomain(A)));
        Assert.Equal(values.Length == 0 && nulls == 0, property.IsContradiction);
    }

    [Fact]
    public void In_list_with_a_non_constant_adds_nothing()
    {
        var property = ConstraintProperty.Empty.AndInList(A, [Int(1), P], null, out var isExact);

        Assert.False(isExact);
        Assert.True(property.GetDomain(A).IsUnconstrained);
    }

    [Fact]
    public void In_list_without_buildable_intervals_only_adds_not_null()
    {
        var colRefs = new ColRefTable();
        var column = colRefs.AllocateComputed("f", new SqlType(SqlTypeCategory.Float), isNullable: true);

        var property = ConstraintProperty.Empty.AndInList(column, [Int(1), Int(2)], colRefs, out var isExact);

        Assert.False(isExact);
        Assert.Equal("(-inf,inf)", Describe(property.GetDomain(column)));
    }

    [Fact]
    public void Constant_comparisons_are_returned_once_per_equivalence_class()
    {
        var property = ConstraintProperty.Empty.AndComparison(A, P, LessOrEqual).AndComparison(B, P, LessOrEqual);
        var classes = ColRefEquivalenceClasses.Empty.AddEquality(A, B);

        var result = property.ExtractConstantComparisons(classes);

        Assert.Equal([new ScaComp(ComparisonOperator.LessThanOrEqual, new ScaColRef(A), P)], result);
    }

    [Theory]
    [InlineData(Less, ComparisonOperator.LessThan)]
    [InlineData(Equal, ComparisonOperator.Equal)]
    [InlineData(Greater, ComparisonOperator.GreaterThan)]
    [InlineData(NotEqual, ComparisonOperator.NotEqual)]
    [InlineData(GreaterOrEqual, ComparisonOperator.GreaterThanOrEqual)]
    public void Constant_comparison_operator_follows_the_mask(int mask, ComparisonOperator op)
    {
        var property = ConstraintProperty.Empty.AndComparison(A, P, mask);

        var result = property.ExtractConstantComparisons(ColRefEquivalenceClasses.Empty);

        Assert.Equal([new ScaComp(op, new ScaColRef(A), P)], result);
    }

    [Fact]
    public void Startup_equality_over_a_nullable_range_adds_is_null()
    {
        var domain = Range(ComparisonOperator.GreaterThanOrEqual, 1, ComparisonOperator.LessThanOrEqual, 10)
            .Union(ConstraintDomain.NullOnly);

        var expected = Or(
            new ScaIsNull(P, IsNotNull: false),
            And(Compare(ComparisonOperator.GreaterThanOrEqual, 1), Compare(ComparisonOperator.LessThanOrEqual, 10)));

        Assert.Equal(expected, Startup(domain, Equal));
    }

    [Fact]
    public void Startup_equality_over_a_not_null_range_is_a_conjunction()
    {
        var domain = Range(ComparisonOperator.GreaterThan, 1, ComparisonOperator.LessThan, 10);

        var expected = And(Compare(ComparisonOperator.GreaterThan, 1), Compare(ComparisonOperator.LessThan, 10));

        Assert.Equal(expected, Startup(domain, Equal));
    }

    [Fact]
    public void Startup_equality_over_one_value_and_over_a_hole()
    {
        Assert.Equal(Compare(ComparisonOperator.Equal, 5), Startup(ConstraintDomain.FromEquals(5), Equal));
        Assert.Equal(
            Compare(ComparisonOperator.NotEqual, 5),
            Startup(ConstraintDomain.FromComparison(ComparisonOperator.NotEqual, 5), Equal));
    }

    [Fact]
    public void Startup_not_equal_needs_a_constant_column()
    {
        Assert.Equal(Compare(ComparisonOperator.NotEqual, 5), Startup(ConstraintDomain.FromEquals(5), NotEqual));
        Assert.Null(Startup(Range(ComparisonOperator.GreaterThan, 1, ComparisonOperator.LessThan, 10), NotEqual));
    }

    [Theory]
    [InlineData(true, Greater, ComparisonOperator.LessThan, 10)]
    [InlineData(true, GreaterOrEqual, ComparisonOperator.LessThanOrEqual, 10)]
    [InlineData(false, GreaterOrEqual, ComparisonOperator.LessThan, 10)]
    [InlineData(true, Less, ComparisonOperator.GreaterThan, 1)]
    [InlineData(true, LessOrEqual, ComparisonOperator.GreaterThanOrEqual, 1)]
    [InlineData(false, LessOrEqual, ComparisonOperator.GreaterThan, 1)]
    public void Startup_inequality_compares_with_the_range_end(bool inclusive, int mask, ComparisonOperator op, int value)
    {
        var domain = Range(
            inclusive ? ComparisonOperator.GreaterThanOrEqual : ComparisonOperator.GreaterThan,
            1,
            inclusive ? ComparisonOperator.LessThanOrEqual : ComparisonOperator.LessThan,
            10);

        Assert.Equal(Compare(op, value), Startup(domain, mask));
    }

    [Fact]
    public void Startup_over_an_unbounded_end_is_empty()
    {
        Assert.Null(Startup(ConstraintDomain.FromComparison(ComparisonOperator.GreaterThan, 1), Greater));
        Assert.Null(Startup(ConstraintDomain.FromComparison(ComparisonOperator.LessThan, 1), Less));
    }

    [Fact]
    public void Startup_over_a_null_only_column_is_is_null_for_equality_alone()
    {
        Assert.Equal(new ScaIsNull(P, IsNotNull: false), Startup(ConstraintDomain.NullOnly, Equal));
        Assert.Null(Startup(ConstraintDomain.NullOnly, Less));
    }

    [Fact]
    public void Startup_without_an_interval_or_in_a_contradiction_is_empty()
    {
        Assert.Null(Startup(ConstraintDomain.NotNull, Equal));
        Assert.Null(ConstraintProperty.Contradiction.StartupPredicate(ColRefEquivalenceClasses.Empty));
    }

    [Theory]
    [InlineData(15, true)]
    [InlineData(16, false)]
    public void Startup_is_dropped_above_48_nodes(int count, bool kept)
    {
        var domain = ConstraintDomain.FromInList(Enumerable.Range(1, count).Select(v => (object?)v), isNot: false);

        Assert.Equal(kept, Startup(domain, Equal) is not null);
    }

    [Theory]
    [InlineData(false, ComparisonOperator.Equal, 2, "(10,20]")]
    [InlineData(false, ComparisonOperator.Equal, 1, "(-inf,10] null")]
    [InlineData(false, ComparisonOperator.Equal, 4, "(30,inf)")]
    [InlineData(false, ComparisonOperator.LessThanOrEqual, 2, "(-inf,20] null")]
    [InlineData(false, ComparisonOperator.LessThan, 2, "(-inf,10] null")]
    [InlineData(false, ComparisonOperator.GreaterThan, 2, "(20,inf)")]
    [InlineData(false, ComparisonOperator.GreaterThanOrEqual, 2, "(10,inf)")]
    [InlineData(false, ComparisonOperator.NotEqual, 2, "(-inf,10] (20,inf) null")]
    [InlineData(false, ComparisonOperator.Equal, 9, "")]
    [InlineData(false, ComparisonOperator.GreaterThanOrEqual, 1, "(-inf,inf) null")]
    [InlineData(false, ComparisonOperator.GreaterThan, 0, "(-inf,inf) null")]
    [InlineData(true, ComparisonOperator.Equal, 2, "[10,20)")]
    public void Partition_number_comparison_becomes_boundary_intervals(bool rangeRight, ComparisonOperator op, int number, string domain)
    {
        var result = ConstraintProperty.FromPartitionNumberComparison(op, constantOnLeft: false, number, [10, 20, 30], rangeRight);

        Assert.Equal(domain, Describe(result!.ToDomain()));
    }

    [Theory]
    [InlineData(false, 1, " null")]
    [InlineData(false, 2, "(-inf,10]")]
    [InlineData(true, 1, "")]
    [InlineData(true, 2, "(-inf,10) null")]
    public void Partition_number_equality_around_a_null_boundary(bool rangeRight, int number, string domain)
    {
        var result = ConstraintProperty.FromPartitionNumberComparison(
            ComparisonOperator.Equal, constantOnLeft: false, number, [null, 10], rangeRight);

        Assert.Equal(domain, Describe(result!.ToDomain()));
    }

    [Fact]
    public void Partition_numbers_above_a_null_boundary_exclude_null_without_an_interval()
    {
        var result = ConstraintProperty.FromPartitionNumberComparison(
            ComparisonOperator.GreaterThan, constantOnLeft: false, 1, [null, 10], isRangeRight: false);

        Assert.False(result!.HasIntervals);
        Assert.Equal("(-inf,inf)", Describe(result.ToDomain()));
    }

    [Fact]
    public void Partition_number_comparison_reverses_a_constant_on_the_left_and_rejects_null()
    {
        var reversed = ConstraintProperty.FromPartitionNumberComparison(
            ComparisonOperator.LessThan, constantOnLeft: true, 2, [10, 20, 30], isRangeRight: false);

        Assert.Equal("(20,inf)", Describe(reversed!.ToDomain()));
        Assert.Null(ConstraintProperty.FromPartitionNumberComparison(
            ComparisonOperator.Equal, constantOnLeft: false, null, [10], isRangeRight: false));
    }

    [Fact]
    public void Cardinality_intervals_of_a_contradiction()
    {
        var result = ConstraintProperty.Contradiction.TranslateIntervalsForCardinality(ColRefEquivalenceClasses.Empty);

        Assert.True(result.IsContradiction);
        Assert.Empty(result.Columns);
    }

    [Fact]
    public void Cardinality_intervals_carry_bound_codes_for_every_column_of_a_set()
    {
        var domain = Range(ComparisonOperator.GreaterThan, 1, ComparisonOperator.LessThanOrEqual, 10)
            .Union(ConstraintDomain.NullOnly);
        var property = ConstraintProperty.Empty.Constrain(A, domain);

        var result = property.TranslateIntervalsForCardinality(ColRefEquivalenceClasses.Empty.AddEquality(A, B));

        Assert.False(result.IsContradiction);
        foreach (var column in new[] { A, B })
        {
            var interval = result.Columns[column];
            Assert.True(interval.IsNullable);
            Assert.Equal(
                [
                    new IntervalElement(1m, EngineHistogramIntervalFilter.GreaterThan),
                    new IntervalElement(10m, EngineHistogramIntervalFilter.LessThanOrEqual),
                ],
                interval.Bounds!);
        }
    }

    [Fact]
    public void Cardinality_intervals_skip_a_column_that_is_only_not_null()
    {
        var property = ConstraintProperty.Empty.Constrain(A, ConstraintDomain.NotNull);

        var result = property.TranslateIntervalsForCardinality(ColRefEquivalenceClasses.Empty);

        Assert.False(result.IsContradiction);
        Assert.Empty(result.Columns);
    }

    [Fact]
    public void Cardinality_intervals_flag_a_not_null_set_without_bounds()
    {
        var property = ConstraintProperty.Empty.Constrain(A, ConstraintDomain.NotNull).AndComparison(A, P, Equal);

        var result = property.TranslateIntervalsForCardinality(ColRefEquivalenceClasses.Empty);

        Assert.True(result.IsContradiction);
        Assert.Null(result.Columns[A].Bounds);
    }
}
