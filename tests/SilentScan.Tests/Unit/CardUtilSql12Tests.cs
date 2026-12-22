using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public class CardUtilSql12Tests
{
    private const int LessThan = 1;
    private const int EqualTo = 2;
    private const int LessOrEqual = 3;
    private const int GreaterThan = 4;
    private const int NotEqualTo = 5;
    private const int GreaterOrEqual = 6;

    private static readonly ColRefId A = new(0);
    private static readonly ColRefId B = new(1);
    private static readonly ColRefId C = new(2);

    [Theory]
    [InlineData(2, true)]
    [InlineData(0x42, true)]
    [InlineData(0xc0, true)]
    [InlineData(1, false)]
    [InlineData(5, false)]
    [InlineData(0x25, false)]
    public void Equality_kinds(int kind, bool expected) => Assert.Equal(expected, CardUtilSql12.FEquals(kind));

    [Fact]
    public void Child_stats_without_columns_have_no_source()
    {
        var none = ScalarStatsInfo.None;

        Assert.Equal(none, CardUtilSql12.CombineChildStatsInfo([]));
        Assert.Equal(none, CardUtilSql12.CombineChildStatsInfo([none, none]));
    }

    [Fact]
    public void Child_stats_keep_one_source_and_become_several_on_a_second()
    {
        var first = new ScalarStatsInfo(ScalarSourceKind.OneSource, 7);
        var other = new ScalarStatsInfo(ScalarSourceKind.OneSource, 8);
        var several = new ScalarStatsInfo(ScalarSourceKind.SeveralSources, -1);

        Assert.Equal(first, CardUtilSql12.CombineChildStatsInfo([ScalarStatsInfo.None, first, first]));
        Assert.Equal(several, CardUtilSql12.CombineChildStatsInfo([first, other, first]));
        Assert.Equal(several, CardUtilSql12.CombineChildStatsInfo([several, first]));
        Assert.Equal(several, CardUtilSql12.CombineChildStatsInfo([first, several]));
    }

    [Theory]
    [InlineData(0x18000, false)]
    [InlineData(0x17fff, true)]
    public void Child_stats_check_the_stack_and_collect_every_child(long stack, bool raises)
    {
        var sink = new FakeSink();
        var collected = new List<ScalarStatsInfo>();
        var child = new ScalarStatsInfo(ScalarSourceKind.OneSource, 3);

        var result = CardUtilSql12.GetChildStatsInfo([() => child, () => ScalarStatsInfo.None], stack, sink, collected);

        Assert.Equal(child, result);
        Assert.Equal([child, ScalarStatsInfo.None], collected);
        Assert.Equal(raises ? 1 : 0, sink.Errors.Count(e => e == new EngineError(8621, 17, 2)));
    }

    [Theory]
    [InlineData(0.0, 10.0, 0.0)]
    [InlineData(1.0, 10.0, 1.0)]
    [InlineData(100.0, 0.0, 1.0)]
    [InlineData(100.0, 101.0, 100.0)]
    [InlineData(100.0, 10.0, 10.0)]
    public void Combined_distinct_of_one_column(double rows, double distinct, double expected) =>
        Assert.Equal(expected, GroupByAndTopCardinalityEstimator.CombineDistinctCounts(rows, [distinct], CardinalityModelOptions.New()), 9);

    [Fact]
    public void A_calculator_that_succeeds_is_returned_with_its_probability()
    {
        var calculator = new FakeCalculator(0.25);

        var result = CardUtilSql12.ProbCalculateFilter(() => calculator, ignoredForAncestors: false, fixedFilterContextFlag: true);

        Assert.Equal(0.25, result.Probability);
        Assert.Same(calculator, result.Calculator);
    }

    [Fact]
    public void An_ignored_filter_under_the_context_flag_uses_the_fixed_maximum()
    {
        var result = CardUtilSql12.ProbCalculateFilter(() => new FakeCalculator(0.25), ignoredForAncestors: true, fixedFilterContextFlag: true);

        Assert.Equal(1.0, result.Probability);
        Assert.IsType<FixedSelectivityCalculator>(result.Calculator);
    }

    [Fact]
    public void An_ignored_filter_without_the_context_flag_keeps_its_calculator()
    {
        var result = CardUtilSql12.ProbCalculateFilter(() => new FakeCalculator(0.25), ignoredForAncestors: true, fixedFilterContextFlag: false);

        Assert.Equal(0.25, result.Probability);
    }

    [Fact]
    public void A_failed_calculator_retries_with_its_fallback()
    {
        var fallback = new FakeCalculator(0.5);

        var result = CardUtilSql12.ProbCalculateFilter(() => new FakeCalculator(null, fallback, true), false, false);

        Assert.Equal(0.5, result.Probability);
        Assert.Same(fallback, result.Calculator);
    }

    [Fact]
    public void A_failed_calculator_without_retry_gives_zero()
    {
        var result = CardUtilSql12.ProbCalculateFilter(() => new FakeCalculator(null, new FakeCalculator(0.5), false), false, false);

        Assert.Equal(0.0, result.Probability);
        Assert.Null(result.Calculator);
    }

    [Theory]
    [InlineData(0, 0, 5, 9, 0.1)]
    [InlineData(1, 0, 5, 9, 0.2)]
    [InlineData(0, 1, 5, 9, 0.2)]
    [InlineData(0, 0, 6, 9, 0.2)]
    [InlineData(0, 0, 5, 8, 0.2)]
    public void Two_identical_sources_are_guessed_as_an_equality_join(int leftKind, int rightKind, int firstId, int secondId, double expected)
    {
        var result = CardUtilSql12.ProbCalculateJoin(
            new JoinSourceDescriptor(leftKind, 5, 9),
            new JoinSourceDescriptor(rightKind, firstId, secondId),
            () => new FakeCalculator(0.1),
            () => new FakeCalculator(0.2),
            () => new FakeCalculator(0.3));

        Assert.Equal(expected, result.Probability);
    }

    [Fact]
    public void A_join_without_descriptors_or_simple_estimate_uses_the_predicate_calculator()
    {
        var result = CardUtilSql12.ProbCalculateJoin(
            null, null, () => new FakeCalculator(0.1), () => null, () => new FakeCalculator(0.3));

        Assert.Equal(0.3, result.Probability);
    }

    [Fact]
    public void A_column_outside_the_output_is_excluded_and_nothing_left_gives_the_trivial_plan()
    {
        var plan = Plan(Properties() with { OutputColumns = ColRefSet.Empty }, ColRefSet.From([A, B]), 0);

        Assert.Equal(DistinctPlanKind.Trivial, plan!.Kind);
        Assert.Equal(ColRefSet.From([A, B]), plan.CoveredColumns);
    }

    [Fact]
    public void At_most_one_row_excludes_every_column()
    {
        var plan = Plan(Properties() with { Cardinality = 1.0 }, ColRefSet.From([A, B]), 0);

        Assert.Equal(DistinctPlanKind.Trivial, plan!.Kind);
    }

    [Fact]
    public void Columns_of_the_property_sets_are_excluded_and_added_to_the_plan()
    {
        var properties = Properties() with { OffsetB0Columns = ColRefSet.Singleton(A), ConstraintColumns = ColRefSet.Singleton(B) };

        var plan = Plan(properties, ColRefSet.From([A, B, C]), 0);

        Assert.Equal(DistinctPlanKind.Collection, plan!.Kind);
        Assert.Equal(ColRefSet.From([A, B, C]), plan.CoveredColumns);
    }

    [Theory]
    [InlineData(1, null)]
    [InlineData(0, DistinctPlanKind.Collection)]
    public void The_two_column_flag_drops_a_single_column_plan(int flags, object? expected) =>
        Assert.Equal((DistinctPlanKind?)expected, Plan(Properties(), ColRefSet.Singleton(A), flags)?.Kind);

    [Fact]
    public void A_covered_key_gives_the_unique_key_plan_over_the_requested_columns()
    {
        var seen = new List<ColRefId>();
        var properties = Properties() with
        {
            KeyColumns = ColRefSet.Singleton(C),
            ExtraColumns = ColRefSet.Singleton(C),
            CoversKey = columns =>
            {
                seen.AddRange(columns);
                return true;
            },
        };

        var plan = Plan(properties, ColRefSet.From([A, B]), 0);

        Assert.Equal(DistinctPlanKind.UniqueKey, plan!.Kind);
        Assert.Equal(ColRefSet.From([A, B]), plan.CoveredColumns);
        Assert.Equal([A, B, C], seen);
    }

    [Fact]
    public void The_distinct_plan_checks_the_stack()
    {
        var sink = new FakeSink();

        CardUtilSql12.PlanDistinctCount(Properties(), ColRefSet.Singleton(A), 0, 0x17fff, sink);

        Assert.Equal([new EngineError(8621, 17, 2)], sink.Errors);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(5, true)]
    [InlineData(6, false)]
    public void Implied_join_takes_the_classes_by_join_type(int joinType, bool usesCrossProduct)
    {
        var given = ColRefEquivalenceClasses.Empty.AddEquality(A, B);
        var cross = ColRefEquivalenceClasses.Empty.AddEquality(A, C);
        var predicates = new List<ScalarOp>();

        var added = CardUtilSql12.AddImpliedJoin(
            joinType, given, () => cross, ColRefSet.Singleton(A), ColRefSet.From([B, C]), predicates, countOnly: false);

        Assert.Equal(1, added);
        var comparison = Assert.IsType<ScaComp>(Assert.Single(predicates));
        Assert.Equal(ComparisonOperator.Equal, comparison.Operator);
        Assert.Equal(new ScaColRef(A), comparison.Left);
        Assert.Equal(new ScaColRef(usesCrossProduct ? C : B), comparison.Right);
    }

    [Fact]
    public void Implied_join_skips_a_set_on_one_side_or_already_compared_and_can_only_count()
    {
        var classes = ColRefEquivalenceClasses.Empty.AddEquality(A, B);
        var left = ColRefSet.Singleton(A);
        var right = ColRefSet.Singleton(B);
        var existing = new List<ScalarOp> { new ScaComp(ComparisonOperator.Equal, new ScaColRef(B), new ScaColRef(C)) };
        var none = new List<ScalarOp>();

        Assert.Equal(0, CardUtilSql12.AddImpliedJoin(1, classes, () => null, left, ColRefSet.Singleton(C), none, false));
        Assert.Equal(0, CardUtilSql12.AddImpliedJoin(1, classes, () => null, left, right, existing, false));
        Assert.Equal(0, CardUtilSql12.AddImpliedJoin(2, classes, () => null, left, right, none, false));
        Assert.Equal(1, CardUtilSql12.AddImpliedJoin(1, classes, () => null, left, right, none, true));
        Assert.Empty(none);
        Assert.Single(existing);
    }

    [Fact]
    public void Intersected_bounds_keep_the_common_range()
    {
        var result = CardUtilSql12.CombineBounds(
            [[Bound(1, GreaterThan), Bound(10, LessOrEqual)], [Bound(5, GreaterOrEqual)]], isOr: false);

        Assert.Equal([Bound(5, GreaterOrEqual), Bound(10, LessOrEqual)], result);
    }

    [Fact]
    public void Disjoint_and_gives_no_values()
    {
        Assert.Null(CardUtilSql12.CombineBounds([[Bound(1, LessThan)], [Bound(5, GreaterThan)]], isOr: false));
    }

    [Fact]
    public void Touching_bounds_give_a_point_and_a_hole()
    {
        Assert.Equal(
            [Bound(5, EqualTo)],
            CardUtilSql12.CombineBounds([[Bound(5, LessOrEqual)], [Bound(5, GreaterOrEqual)]], isOr: false));
        Assert.Equal(
            [Bound(5, NotEqualTo)],
            CardUtilSql12.CombineBounds([[Bound(5, LessThan)], [Bound(5, GreaterThan)]], isOr: true));
    }

    [Fact]
    public void Missing_list_means_no_values_and_empty_list_means_all_values()
    {
        List<IntervalElement> one = [Bound(1, GreaterThan)];

        Assert.Null(CardUtilSql12.CombineBounds([null, one], isOr: false));
        Assert.Equal(one, CardUtilSql12.CombineBounds([[], one], isOr: false));
        Assert.Empty(CardUtilSql12.CombineBounds([[], []], isOr: false)!);
        Assert.Equal(one, CardUtilSql12.CombineBounds([null, one], isOr: true));
        Assert.Empty(CardUtilSql12.CombineBounds([[], one], isOr: true)!);
        Assert.Null(CardUtilSql12.CombineBounds([null, null], isOr: true));
    }

    [Fact]
    public void Adding_a_second_interval_intersects_and_flags_a_not_null_column_without_values()
    {
        var collection = new IntervalCollectionForCE();

        collection.Add(A, new IntervalForCE(true, [Bound(1, LessThan)]));
        collection.Add(A, new IntervalForCE(true, [Bound(5, GreaterThan)]));

        Assert.False(collection.IsContradiction);
        Assert.Null(collection.Columns[A].Bounds);

        collection.Add(A, new IntervalForCE(false, []));

        Assert.True(collection.IsContradiction);
        Assert.False(collection.Columns[A].IsNullable);
    }

    [Fact]
    public void Intervals_of_a_predicate_route_every_parse_result()
    {
        var codes = new[] { 1, 2, 3, 4, 0, 5 };
        var predicate = Conjunction(codes);
        var single = new HashSet<ColRefId>();
        var unhandled = new List<ScalarOp>();

        var result = CardUtilSql12.IntervalsForExpression(
            predicate,
            op => Parsed(op, new IntervalForCE(false, [Bound(5, GreaterOrEqual)])),
            _ => new IntervalForCE(true, [Bound(5, LessOrEqual)]),
            single,
            unhandled,
            _ => false,
            dropIgnored: true,
            wantsContradiction: false,
            out var contradiction);

        Assert.False(contradiction);
        var interval = result!.Columns[new ColRefId(1)];
        Assert.False(interval.IsNullable);
        Assert.Equal([Bound(5, EqualTo)], interval.Bounds!);
        Assert.Equal(new HashSet<ColRefId> { new(1), new(2) }, single);
        Assert.Equal([0, 5], unhandled.Select(Code));
    }

    [Fact]
    public void A_contradiction_result_returns_no_collection_when_asked_for()
    {
        var result = CardUtilSql12.IntervalsForExpression(
            Conjunction([5]),
            op => Parsed(op, null),
            _ => null,
            null,
            [],
            _ => false,
            false,
            wantsContradiction: true,
            out var contradiction);

        Assert.Null(result);
        Assert.True(contradiction);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public void An_ignored_conjunct_is_dropped_only_under_the_session_flag(bool dropIgnored, int expected)
    {
        var unhandled = new List<ScalarOp>();

        CardUtilSql12.IntervalsForExpression(
            Conjunction([2]), op => Parsed(op, null), _ => null, null, unhandled, _ => true, dropIgnored, false, out _);

        Assert.Equal(expected, unhandled.Count);
    }

    [Fact]
    public void A_null_only_interval_counts_as_one_value()
    {
        var single = new HashSet<ColRefId>();

        CardUtilSql12.IntervalsForExpression(
            Conjunction([1]),
            op => Parsed(op, new IntervalForCE(true, null)),
            _ => null,
            single,
            [],
            _ => false,
            false,
            false,
            out _);

        Assert.Equal([new ColRefId(1)], single);
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public void Function_comparison_histograms_report_success(bool failOtherSide, bool continueOnFailure, bool expectOtherVisited)
    {
        var function = new FakeSide(build: "function", collection: "from-collection");
        var other = new FakeSide(build: failOtherSide ? null : "other");
        var histograms = new string?[2];

        var succeeded = CardUtilSql12.TryGetHistogramsForFunctionComparisonJoin<string>(
            [other.Side, function.Side], [false, false], 0, 1, continueOnFailure, histograms, out var column);

        Assert.Equal(!failOtherSide, succeeded);
        Assert.Equal("column", column);
        Assert.Equal(expectOtherVisited ? "from-collection" : null, histograms[1]);
    }

    [Fact]
    public void A_failure_on_the_function_side_stops_at_once()
    {
        var function = new FakeSide(build: null) { StatisticsType = 2 };
        var other = new FakeSide(build: "other");
        var histograms = new string?[2];

        var succeeded = CardUtilSql12.TryGetHistogramsForFunctionComparisonJoin<string>(
            [function.Side, other.Side], [false, false], 0, 0, true, histograms, out var column);

        Assert.False(succeeded);
        Assert.Null(column);
        Assert.Null(histograms[1]);
    }

    [Theory]
    [InlineData(false, 0u, false)]
    [InlineData(true, 0u, true)]
    [InlineData(false, 0x80u, true)]
    public void Extended_histograms_come_from_the_side_flag_or_the_estimation_flag(bool sideFlag, uint estimationFlags, bool expected)
    {
        var function = new FakeSide(build: "a", collection: "b");
        var other = new FakeSide(build: "c") { SupportsJoinEstimation = false };

        CardUtilSql12.TryGetHistogramsForFunctionComparisonJoin<string>(
            [function.Side, other.Side], [sideFlag, false], estimationFlags, 0, false, new string?[2], out _);

        Assert.Equal(expected, function.Extended);
    }

    private static IntervalElement Bound(int value, int code) => new((decimal)value, code);

    private static DistinctPlanProperties Properties() => new(
        100.0,
        ColRefSet.Empty,
        null,
        ColRefSet.From([A, B, C]),
        ColRefSet.Empty,
        ColRefSet.Empty,
        _ => false,
        (included, _) => new DistinctPlan(DistinctPlanKind.Collection, included));

    private static DistinctPlan? Plan(DistinctPlanProperties properties, ColRefSet requested, int flags) =>
        CardUtilSql12.PlanDistinctCount(properties, requested, flags, 0x18000, new FakeSink());

    private static ScalarOp Conjunction(int[] codes)
    {
        var children = codes.Select((code, i) => (ScalarOp)new ScaComp(ComparisonOperator.Equal, new ScaColRef(new ColRefId(i + 1)), new ScaConst(code, null, false))).ToList();
        return children.Count == 1 ? children[0] : new ScaLogical(LogicalBoolOp.And, EquatableList.From<ScalarOp>(children));
    }

    private static int Code(ScalarOp op) => (int)((ScaConst)((ScaComp)op).Right).Value!;

    private static ParsedFilter Parsed(ScalarOp op, IntervalForCE? interval) =>
        new(Code(op), ((ScaColRef)((ScaComp)op).Left).ColRef, interval);

    private sealed class FakeCalculator(double? probability, ISelectivityCalculator? fallback = null, bool retries = false) : ISelectivityCalculator
    {
        public bool TryCalculate(out double result)
        {
            result = probability ?? 0.0;
            return probability is not null;
        }

        public ISelectivityCalculator? Fallback(out bool retry)
        {
            retry = retries;
            return fallback;
        }
    }

    private sealed class FakeSide(string? build, string? collection = null)
    {
        public int StatisticsType { get; init; }

        public bool SupportsJoinEstimation { get; init; } = true;

        public bool Extended { get; private set; }

        public FunctionJoinSide<string> Side => new(
            StatisticsType,
            SupportsJoinEstimation,
            build is not null,
            () => "column",
            extended =>
            {
                Extended = extended;
                return collection;
            },
            (extended, _) =>
            {
                Extended = extended;
                return build;
            });
    }
}
