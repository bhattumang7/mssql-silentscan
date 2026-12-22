using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public class CardUtilSql12JoinPlannerTests
{
    private static readonly ColRefId A = new(0);
    private static readonly ColRefId B = new(1);
    private static readonly ColRefId C = new(2);
    private static readonly ColRefId D = new(3);

    [Theory]
    [InlineData(JoinUtility.Inner, 10.0, 40.0, 0.025)]
    [InlineData(JoinUtility.LeftSemi, 10.0, 40.0, 1.0)]
    [InlineData(JoinUtility.LeftSemi, 40.0, 10.0, 0.25)]
    [InlineData(JoinUtility.RightSemi, 10.0, 40.0, 0.25)]
    [InlineData(JoinUtility.LeftAntiSemi, 40.0, 10.0, 0.75)]
    [InlineData(JoinUtility.LeftAntiSemi, 10.0, 40.0, 0.1)]
    [InlineData(JoinUtility.Inner, 0.0, 40.0, 0.0)]
    public void Distinct_count_calculator(int joinType, double first, double second, double expected)
    {
        var calculator = new SimpleJoinWithDistinctCountsCalculator(joinType, true, (side, _) => side == 0 ? first : second);

        Assert.True(calculator.TryCalculate(out var probability));
        Assert.Equal(expected, probability, 12);
    }

    [Theory]
    [InlineData(true, 0.125)]
    [InlineData(false, 0.25)]
    public void Filtering_ratio_applies_only_with_distinct_counts(bool useDistinctCounts, double expected)
    {
        var calculator = new SimpleJoinWithDistinctCountsCalculator(
            JoinUtility.LeftSemi,
            useDistinctCounts,
            (side, context) => side == 0 ? 40.0 : context && useDistinctCounts ? 5.0 : 10.0);

        Assert.True(calculator.TryCalculate(out var probability));
        Assert.Equal(expected, probability, 12);
    }

    [Theory]
    [InlineData(JoinUtility.Inner, 100.0, 200.0, 0.01)]
    [InlineData(JoinUtility.Inner, 0.0, 200.0, 1.0)]
    [InlineData(JoinUtility.LeftSemi, 100.0, 200.0, 1.0)]
    public void Simple_calculator(int joinType, double first, double second, double expected)
    {
        Assert.True(new SimpleJoinCalculator(joinType, first, second).TryCalculate(out var probability));
        Assert.Equal(expected, probability, 12);
    }

    [Theory]
    [InlineData(0.5, 0.2, 0.2)]
    [InlineData(0.1, 0.2, 0.1)]
    public void Upper_bound_takes_the_smaller(double simple, double bound, double expected)
    {
        var calculator = new SimpleJoinWithUpperBoundCalculator(new FixedSelectivityCalculator(simple), new FixedSelectivityCalculator(bound));

        Assert.True(calculator.TryCalculate(out var probability));
        Assert.Equal(expected, probability, 12);
    }

    [Theory]
    [InlineData(JoinUtility.Inner, true, 0.1)]
    [InlineData(JoinUtility.LeftAntiSemi, true, 0.9)]
    [InlineData(JoinUtility.Inner, false, 0.6)]
    public void Independent_calculator(int joinType, bool conjunctive, double expected)
    {
        var calculator = new IndependentJoinCalculator(
            [new FixedSelectivityCalculator(0.2), new FixedSelectivityCalculator(0.5)],
            joinType,
            conjunctive);

        Assert.True(calculator.TryCalculate(out var probability));
        Assert.Equal(expected, probability, 12);
    }

    [Theory]
    [InlineData(10.0, 40.0, 0.025)]
    [InlineData(500.0, 40.0, 0.002)]
    public void Equalities_use_the_larger_distinct_count(double left, double right, double expected) =>
        Assert.Equal(expected, Probability(Request(And(Equal(A, B), Equal(C, D)), distinct: [left, right])), 12);

    [Theory]
    [InlineData(10.0, 40.0, 0.01)]
    [InlineData(10.0, 500.0, 0.002)]
    public void Non_equality_conjunct_bounds_the_simple_estimate(double left, double right, double expected) =>
        Assert.Equal(expected, Probability(Request(And(Equal(A, B), Compare(ComparisonOperator.LessThan, C, D)), distinct: [left, right], rows: [100.0, 200.0])), 12);

    [Theory]
    [InlineData(JoinUtility.LeftAntiSemi, 1.0)]
    [InlineData(JoinUtility.LeftSemi, 0.25)]
    public void Upper_bound_is_not_applied_to_anti_joins(int joinType, double expected) =>
        Assert.Equal(expected, Probability(Request(And(Equal(A, B), Compare(ComparisonOperator.LessThan, C, D)), joinType, distinct: [40.0, 10.0])), 12);

    [Fact]
    public void Disjunction_with_null_checks_uses_distinct_counts() =>
        Assert.Equal(0.025, Probability(Request(Or(new ScaIsNull(new ScaColRef(A), false), Equal(A, B)), distinct: [10.0, 40.0])), 12);

    [Fact]
    public void Nested_disjunctions_are_read_as_one_list() =>
        Assert.Equal(0.025, Probability(Request(Or(Or(Equal(A, B), new ScaIsNull(new ScaColRef(A), false)), new ScaIsNull(new ScaColRef(B), false)), distinct: [10.0, 40.0])), 12);

    [Fact]
    public void Disjunction_needs_the_compatibility_gate() =>
        Assert.Equal(0.01, Probability(Request(Or(new ScaIsNull(new ScaColRef(A), false), Equal(A, B)), distinct: [10.0, 40.0], fixes: false)), 12);

    [Fact]
    public void Disjunction_of_two_equalities_is_unhandled() =>
        Assert.Equal(0.01, Probability(Request(Or(Equal(A, B), Equal(C, D)), distinct: [10.0, 40.0])), 12);

    [Fact]
    public void Null_checked_column_outside_the_equality_is_unhandled() =>
        Assert.Equal(0.01, Probability(Request(Or(new ScaIsNull(new ScaColRef(C), false), Equal(A, B)), distinct: [10.0, 40.0])), 12);

    [Theory]
    [InlineData(100.0, 200.0, 0.01)]
    [InlineData(5.0, 8.0, 0.1)]
    public void One_column_side_adds_an_upper_bound(double left, double right, double expected)
    {
        var request = Request(Compare(ComparisonOperator.Equal, new ScaColRef(A), Both(B, C)), rows: [left, right], useDistinctCounts: false)
            with
        { PlanOneSidedPredicate = (_, _) => new FixedSelectivityCalculator(0.1) };

        Assert.Equal(expected, Probability(request), 12);
    }

    [Fact]
    public void Coarse_comparison_calculator_is_kept()
    {
        var request = Request(Equal(A, B)) with
        {
            PlanComparison = _ => new JoinComparisonCalculator(new FixedSelectivityCalculator(0.3), true),
        };

        Assert.Equal(0.3, Probability(request), 12);
    }

    [Fact]
    public void Predicate_touching_one_input_has_no_calculator() =>
        Assert.Null(CardUtilSql12.PlanSemiSimpleJoinEstimate(Request(Equal(A, C))));

    [Fact]
    public void One_sided_conjunct_needs_its_calculator() =>
        Assert.Throws<UnmodeledEstimateException>(() => Probability(Request(And(Equal(A, B), Equal(A, C)))));

    [Fact]
    public void One_sided_conjunct_multiplies_with_the_join_estimate()
    {
        var request = Request(And(Equal(A, B), Equal(A, C)), distinct: [10.0, 40.0]) with
        {
            PlanOneSidedConjuncts = (_, _) => new FixedSelectivityCalculator(0.5),
        };

        Assert.Equal(0.0125, Probability(request), 12);
    }

    [Fact]
    public void One_sided_conjunct_under_a_semi_join_is_not_modelled()
    {
        var request = Request(And(Equal(A, B), Equal(A, C)), JoinUtility.LeftSemi) with
        {
            PlanOneSidedConjuncts = (_, _) => new FixedSelectivityCalculator(0.5),
        };

        Assert.Throws<UnmodeledEstimateException>(() => Probability(request));
    }

    private static double Probability(SemiSimpleJoinRequest request)
    {
        Assert.True(CardUtilSql12.PlanSemiSimpleJoinEstimate(request)!.TryCalculate(out var probability));
        return probability;
    }

    private static SemiSimpleJoinRequest Request(
        ScalarOp predicate,
        int joinType = JoinUtility.Inner,
        double[]? distinct = null,
        double[]? rows = null,
        bool fixes = true,
        bool useDistinctCounts = true)
    {
        var distinctCounts = distinct ?? [10.0, 10.0];
        var rowCounts = rows ?? [100.0, 1000.0];
        return new SemiSimpleJoinRequest(
            predicate,
            [Side(rowCounts[0], A, C), Side(rowCounts[1], B, D)],
            joinType,
            fixes,
            useDistinctCounts,
            null,
            _ => null,
            null,
            columns => columns.Count,
            (_, _) => null,
            (side, _, _) => distinctCounts[side],
            long.MaxValue,
            new FailingSink());
    }

    private static DistinctPlanProperties Side(double rows, ColRefId first, ColRefId second) => new(
        rows,
        ColRefSet.Empty,
        null,
        ColRefSet.From([first, second]),
        ColRefSet.Empty,
        ColRefSet.Empty,
        _ => false,
        (included, _) => new DistinctPlan(DistinctPlanKind.Collection, included));

    private static ScaComp Equal(ColRefId left, ColRefId right) => Compare(ComparisonOperator.Equal, left, right);

    private static ScaComp Compare(ComparisonOperator op, ColRefId left, ColRefId right) =>
        Compare(op, new ScaColRef(left), new ScaColRef(right));

    private static ScaComp Compare(ComparisonOperator op, ScalarOp left, ScalarOp right) => new ScaComp(op, left, right);

    private static ScaArithmetic Both(ColRefId first, ColRefId second) =>
        new ScaArithmetic("+", new ScaColRef(first), new ScaColRef(second));

    private static ScaLogical And(params ScalarOp[] children) => new ScaLogical(LogicalBoolOp.And, EquatableList.From<ScalarOp>(children));

    private static ScaLogical Or(params ScalarOp[] children) => new ScaLogical(LogicalBoolOp.Or, EquatableList.From<ScalarOp>(children));

    private sealed class FailingSink : IEngineErrorSink
    {
        public void Report(EngineError raised) => Assert.Fail($"engine error {raised}");
    }
}
