using SilentScan.Core.Optimizer.Engine.Rules;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class IndexStrategyIndexCalleeTests
{
    private static ColRefId Id(int id) => new(id);

    private static ColRefSet Columns(params int[] ids) => ColRefSet.From(ids.Select(Id));

    private static IndexStrategyPredicateInfo Info(int kind, int column, byte marks = 0) =>
        new(kind, column) { Marks = marks };

    private static IndexStrategyOperand Table(int column) =>
        new(0x63) { Column = new IndexStrategyColumnRef(Id(column), 0x23), UsedColumns = Columns(column) };

    private static IndexStrategyOperand Value(int operatorId = 0x62, int? intrinsic = null) =>
        new(operatorId) { IntrinsicId = intrinsic };

    private static IndexStrategyConvertedColumns Converted(int? implicitColumn = null, int? safeColumn = null) =>
        new(
            operand => operand.OperatorId == 0x60 && implicitColumn is { } i ? Id(i) : null,
            operand => operand.OperatorId == 0x60 && safeColumn is { } s ? Id(s) : null);

    private static IndexStrategyTableFacts Owner(byte flags = 0) => new() { Columns = Columns(1, 3, 5), FlagsD2 = flags };

    private static IndexStrategyConjunct Comparison(
        int type,
        IndexStrategyOperand first,
        IndexStrategyOperand second,
        int operatorId = 0x64) =>
        new() { OperatorId = operatorId, ComparisonType = type, Values = [first, second] };

    [Theory]
    [InlineData(true, true, true, true, true, false, 0)]
    [InlineData(false, true, true, true, true, false, 1)]
    [InlineData(true, false, true, true, true, false, 2)]
    [InlineData(true, true, false, true, true, false, 4)]
    [InlineData(true, true, true, false, true, false, 8)]
    [InlineData(true, true, true, true, false, false, 16)]
    [InlineData(true, true, true, true, true, true, 32)]
    public void EachSetOptionHasItsOwnFailingBit(
        bool nulls,
        bool quoted,
        bool concat,
        bool warnings,
        bool padding,
        bool roundAbort,
        int expected)
    {
        var options = new IndexStrategySetOptions(nulls, quoted, concat, warnings, padding, roundAbort);

        Assert.Equal(expected, options.FailingOptions);
        Assert.Equal(expected == 0, options.AllowsFilteredIndex);
    }

    [Theory]
    [InlineData(1, 4)]
    [InlineData(4, 1)]
    [InlineData(3, 6)]
    [InlineData(6, 3)]
    [InlineData(2, 2)]
    [InlineData(5, 5)]
    [InlineData(0x25, 0x25)]
    [InlineData(0x42, 0x42)]
    [InlineData(0xc0, 0xc0)]
    [InlineData(7, 0)]
    public void ComparisonsReverse(int type, int expected) =>
        Assert.Equal(expected, IndexStrategySimpleCompare.Reverse(type));

    [Theory]
    [InlineData(1, 0x64, true)]
    [InlineData(4, 0x64, true)]
    [InlineData(6, 0x64, true)]
    [InlineData(0x42, 0x64, true)]
    [InlineData(5, 0x64, false)]
    [InlineData(0, 0x64, false)]
    [InlineData(2, 0x63, false)]
    public void RangeOnlyComparisonsAreLimited(int type, int operatorId, bool expected)
    {
        var match = IndexStrategySimpleCompare.Match(
            Comparison(type, Table(1), Value(), operatorId),
            Owner(),
            Converted(),
            IndexStrategyCompareMode.Seek);

        Assert.Equal(expected, match is not null);
    }

    [Fact]
    public void AColumnOnTheRightReversesTheComparison()
    {
        var match = IndexStrategySimpleCompare.Match(
            Comparison(1, Value(), Table(3)),
            Owner(),
            Converted(),
            IndexStrategyCompareMode.Seek)!;

        Assert.Equal(Id(3), match.Column);
        Assert.Equal(4, match.ComparisonType);
    }

    [Fact]
    public void TheOtherSideMayNotUseTheTableUnlessAnyOperatorIsAsked()
    {
        var comparison = Comparison(2, Table(1), Table(3));
        var any = IndexStrategyCompareMode.Seek with { AnyOperator = true };

        Assert.Null(IndexStrategySimpleCompare.Match(comparison, Owner(), Converted(), IndexStrategyCompareMode.Seek));
        Assert.NotNull(IndexStrategySimpleCompare.Match(comparison, Owner(), Converted(), any));
    }

    [Theory]
    [InlineData((byte)2, true, 5)]
    [InlineData((byte)0, true, null)]
    [InlineData((byte)2, false, null)]
    public void TheSafeConversionNeedsTheTableFlag(byte flags, bool safe, int? expected)
    {
        var match = IndexStrategySimpleCompare.Match(
            Comparison(2, Value(0x60), Value()),
            Owner(flags),
            Converted(safeColumn: 5),
            IndexStrategyCompareMode.Seek with { SafeConvert = safe });

        Assert.Equal(expected, match?.Column.Value);
    }

    [Theory]
    [InlineData(true, 5)]
    [InlineData(false, null)]
    public void TheImplicitConversionNeedsItsSwitch(bool implicitConvert, int? expected)
    {
        var match = IndexStrategySimpleCompare.Match(
            Comparison(2, Value(), Value(0x60)),
            Owner(),
            Converted(implicitColumn: 5),
            IndexStrategyCompareMode.Seek with { ImplicitConvert = implicitConvert });

        Assert.Equal(expected, match?.Column.Value);
    }

    private static IndexStrategyFilteredIndexFacts Filtered(bool residual, bool implied, bool stops = true) =>
        new()
        {
            FilterColumns = Columns(1),
            FilterLeavesResidualPredicate = residual,
            QueryImpliesFilter = implied,
            NormalizesToTrue = i => i == 1,
            UnmatchedStopsStrategy = stops,
        };

    private static IndexStrategyConjunct Uses(params (int Column, byte Class)[] columns) =>
        new() { UsedColumns = columns.Select(c => new IndexStrategyColumnRef(Id(c.Column), c.Class)).ToList() };

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    public void AFilterMatchesWhenImpliedWithoutResidual(bool residual, bool implied, bool matched)
    {
        var covered = new SortedSet<int>();
        var rest = new SortedSet<int>();

        var result = IndexStrategyFilteredIndexMatching.Process(
            Filtered(residual, implied),
            [Uses((1, 0x23)), Uses((1, 0x23))],
            covered,
            rest);

        Assert.Equal(matched, result.Matched);
        int[] expected = matched ? [1] : [];
        Assert.Equal(expected, covered.ToList());
        Assert.Equal(covered, rest);
        Assert.False(result.UnmatchedIndexWarning);
    }

    [Theory]
    [InlineData(1, (byte)0x3f, false, true, true, true)]
    [InlineData(1, (byte)0x30, false, false, true, false)]
    [InlineData(1, (byte)0x23, false, true, false, false)]
    [InlineData(2, (byte)0x3f, false, true, false, false)]
    [InlineData(1, (byte)0x3f, true, true, false, false)]
    public void AnUnmatchedParameterizedFilterWarns(
        int column,
        byte valueClass,
        bool residual,
        bool stops,
        bool warning,
        bool stopped)
    {
        var result = IndexStrategyFilteredIndexMatching.Process(
            Filtered(residual, false, stops),
            [Uses((column, 0x23), (9, valueClass))],
            new SortedSet<int>(),
            new SortedSet<int>());

        Assert.False(result.Matched);
        Assert.Equal(warning, result.UnmatchedIndexWarning);
        Assert.Equal(stopped, result.StopsStrategy);
    }

    private static IndexStrategySortQuery SortQuery(IndexStrategyIndexFacts index) =>
        new(new IndexStrategyContext(), index, 0, 1, 2.0, false, 0, Columns(1, 2));

    private static IndexStrategySortFacts SortFacts(List<int> constants, bool matches, bool reverse, bool supports) =>
        new()
        {
            OrderPreservingPremap = new Dictionary<int, int> { [1] = 7 },
            MatchRequiredOrder = (_, columns) =>
            {
                constants.AddRange(columns);
                return new IndexStrategyOrderMatch(matches, reverse);
            },
            SupportsReverseScan = _ => supports,
        };

    [Theory]
    [InlineData(true, false, false, true)]
    [InlineData(false, false, true, false)]
    [InlineData(true, true, false, false)]
    [InlineData(true, true, true, true)]
    public void TheRequiredOrderIsMatchedAndReverseNeedsSupport(bool matches, bool reverse, bool supports, bool expected)
    {
        var constants = new List<int>();

        var provided = IndexStrategySortProvided.Provided(
            SortQuery(new IndexStrategyIndexFacts(1)),
            SortFacts(constants, matches, reverse, supports));

        Assert.Equal(expected, provided);
        Assert.Equal([7], constants);
    }

    [Fact]
    public void SortIsProvidedWithoutAnOrderOrForOneRowAndRejectedForPartitionKinds()
    {
        var facts = SortFacts([], false, false, false);
        var query = SortQuery(new IndexStrategyIndexFacts(1));
        var partitioned = new IndexStrategyIndexFacts(1) { HasPartitionScheme = true, StorageAnswersVirtual8 = false };

        Assert.True(IndexStrategySortProvided.Provided(query with { RequiredOrderCount = 0 }, facts));
        Assert.True(IndexStrategySortProvided.Provided(query with { TableRows = 1.0 }, facts));
        var allowing = SortFacts([], true, false, false);
        Assert.False(IndexStrategySortProvided.Provided(
            query with { PartitionColumnUnconstrained = true, Kind = 4 }, allowing));
        Assert.False(IndexStrategySortProvided.Provided(
            query with { PartitionColumnUnconstrained = true, Kind = 5 }, allowing));
        Assert.True(IndexStrategySortProvided.Provided(
            query with { PartitionColumnUnconstrained = true, Kind = 1 }, allowing));
        Assert.False(IndexStrategySortProvided.Provided(query with { Index = partitioned }, allowing));
    }

    [Theory]
    [InlineData(140, (byte)0, 1, true)]
    [InlineData(130, (byte)8, 1, true)]
    [InlineData(130, (byte)0, 1, false)]
    [InlineData(140, (byte)0, 2, false)]
    public void ASinglePartitionMakesThePartitionIdConstant(int level, byte flags, int partitions, bool added)
    {
        var index = new IndexStrategyIndexFacts(1)
        {
            HasPartitionScheme = true,
            PartitionSchemeArgument = partitions,
            PartitionIdColumn = Id(9),
        };
        var constants = new List<int>();
        var query = SortQuery(index) with
        {
            Context = new IndexStrategyContext { CompatibilityLevel = level, Flags6C = flags },
        };

        IndexStrategySortProvided.Provided(query, SortFacts(constants, true, false, false));

        Assert.Equal(added ? [7, 9] : [7], constants);
    }

    private static IndexStrategyInequalityResult Inequalities(
        IReadOnlyList<IndexStrategyPredicateInfo> predicates,
        bool marksRequired = false,
        bool skipsMarked = true,
        IndexStrategyContext? context = null,
        ColRefSet other = default,
        int[]? excluded = null,
        int[]? redundant = null) =>
        IndexStrategyInequalitySeekSearch.Find(new IndexStrategyInequalityQuery(
            context ?? new IndexStrategyContext(),
            predicates,
            null,
            1,
            marksRequired,
            other,
            skipsMarked,
            new SortedSet<int>(excluded ?? []),
            new SortedSet<int>(redundant ?? [])));

    [Theory]
    [InlineData(3, (byte)0, 0)]
    [InlineData(3, (byte)0x80, 1)]
    [InlineData(4, (byte)0x80, 1)]
    [InlineData(9, (byte)0x80, 1)]
    [InlineData(2, (byte)0x80, null)]
    public void OnlyInequalitiesOnThePartitionColumnAreTaken(int kind, byte marks, int? count)
    {
        var found = Inequalities([Info(kind, 1, marks), Info(3, 2)]);

        Assert.Equal(count is null ? 0 : 1, found.Seeks.Added.Count);
        Assert.Equal(count ?? 0, found.Seeks.Count);
    }

    [Theory]
    [InlineData(3, 3, 1)]
    [InlineData(3, 4, 2)]
    [InlineData(4, 4, 1)]
    [InlineData(9, 3, 1)]
    [InlineData(3, 9, 1)]
    public void OneBoundOfEachSideIsTaken(int first, int second, int taken) =>
        Assert.Equal(taken, Inequalities([Info(first, 1), Info(second, 1)]).Seeks.Added.Count);

    [Fact]
    public void ExcludedRedundantAndMarkedConjunctsAreSkipped()
    {
        Assert.Empty(Inequalities([Info(3, 1)], excluded: [0]).Seeks.Added);
        Assert.Empty(Inequalities([Info(3, 1)], redundant: [0]).Seeks.Added);
        Assert.Empty(Inequalities([Info(3, 1, 0x10)]).Seeks.Added);
        Assert.Empty(Inequalities([Info(3, 1, 0x20)]).Seeks.Added);
        Assert.True(Inequalities([Info(3, 1, 0x01)]).ReferencesSeekSpecification);
    }

    [Theory]
    [InlineData((byte)0x10, 4)]
    [InlineData((byte)0x20, 5)]
    public void UnskippedMarksChooseTheKind(byte mark, int kind) =>
        Assert.Equal(kind, Inequalities([Info(3, 1, mark)], skipsMarked: false).Seeks.Count);

    [Theory]
    [InlineData((byte)0x20, false, false, 0)]
    [InlineData((byte)0x10, false, false, 0)]
    [InlineData((byte)0x10, true, false, 1)]
    [InlineData((byte)0x10, false, true, 1)]
    [InlineData((byte)0, false, false, 1)]
    public void OtherColumnsSkipMarkedBounds(byte mark, bool configuration, bool trace, int taken)
    {
        var context = new IndexStrategyContext
        {
            ConfigurationByte202High = configuration,
            TraceFlag = flag => trace && flag == 4119,
        };

        var found = Inequalities([Info(3, 1, mark)], skipsMarked: false, context: context, other: Columns(1));

        Assert.Equal(taken, found.Seeks.Added.Count);
    }

    [Fact]
    public void RequiredSeekMarksRejectMultipleAndASecondRange()
    {
        Assert.Empty(Inequalities([Info(3, 1, 0x20)], marksRequired: true, skipsMarked: false).Seeks.Added);
        Assert.Equal(
            [0],
            Inequalities([Info(3, 1), Info(4, 1, 0x10)], marksRequired: true, skipsMarked: false).Seeks.Added.ToList());
    }

    private static IndexStrategyConjunct Using(params int[] columns) =>
        new()
        {
            OperatorId = 0x64,
            UsedColumns = columns.Select(c => new IndexStrategyColumnRef(Id(c), 0x23)).ToList(),
        };

    private static IndexStrategyConjunct Or(params IndexStrategyConjunct[] operands) =>
        new() { OperatorId = 0x59, LogicalKind = 2, Operands = operands };

    private static IndexStrategyConjunct And(int count) =>
        new() { OperatorId = 0x59, LogicalKind = 0, Operands = Enumerable.Range(0, count).Select(_ => Using(1)).ToList() };

    [Fact]
    public void EveryDisjunctMustUseAColumnOtherThanThePartitionId()
    {
        var table = Columns(1, 2, 3);

        Assert.True(IndexStrategyDisjointIntervals.OutsidePartitionColumn(Or(Using(1), Using(2)), table, Id(3)));
        Assert.False(IndexStrategyDisjointIntervals.OutsidePartitionColumn(Or(Using(1), Using(3)), table, Id(3)));
        Assert.True(IndexStrategyDisjointIntervals.OutsidePartitionColumn(Or(Using(3)), table, null));
    }

    private static IndexStrategyIntervalFacts Intervals(
        int position,
        uint max,
        bool extracts = true,
        int unsorted = -1) =>
        new()
        {
            Probe = request => request.Disjunction.LogicalKind == 2
                ? new IndexStrategyIntervalProbe(position, max)
                : null,
            Extracts = _ => extracts,
            SortsAfterPrevious = (_, i) => i != unsorted,
        };

    private static IndexStrategyIndexFacts Keys(params bool[] descending) =>
        new(1) { KeyColumns = [Id(1), Id(2)], KeyDescending = descending };

    private static IndexStrategyDisjunctSeek? CheckIntervals(
        IndexStrategyConjunct disjunction,
        IndexStrategyIntervalFacts facts,
        IndexStrategyIndexFacts index) =>
        IndexStrategyDisjointIntervals.Check(new IndexStrategyIntervalRequest(disjunction, 0, 0), index, facts);

    [Fact]
    public void TheDisjointIntervalsAddTheShortestDisjunct()
    {
        var found = CheckIntervals(Or(And(2), Using(1)), Intervals(0, 2), Keys());

        Assert.Equal(new IndexStrategyDisjunctSeek(0, 1), found);
    }

    [Fact]
    public void AConjunctionIsProbedChildByChild()
    {
        var both = new IndexStrategyConjunct { OperatorId = 0x59, LogicalKind = 0, Operands = [Using(1), Or(And(2))] };

        Assert.Equal(new IndexStrategyDisjunctSeek(0, 2), CheckIntervals(both, Intervals(0, 2), Keys()));
    }

    [Fact]
    public void TheDisjointIntervalsFailOnShapeOrderOrDirection()
    {
        var index = Keys();

        Assert.Null(CheckIntervals(Using(1), Intervals(0, 2), index));
        Assert.Null(CheckIntervals(Or(Using(1)), Intervals(1, 1), index));
        Assert.Null(CheckIntervals(Or(And(2)), Intervals(0, 1), index));
        Assert.Null(CheckIntervals(Or(And(2)), Intervals(0, 2), Keys(false, true)));
        Assert.Null(CheckIntervals(Or(And(2)), Intervals(0, 3), index));
        Assert.Null(CheckIntervals(Or(And(2)), Intervals(0, 2, extracts: false), index));
        Assert.Null(CheckIntervals(Or(And(2), And(2)), Intervals(0, 2, unsorted: 1), index));
        Assert.NotNull(CheckIntervals(Or(And(2), And(2)), Intervals(0, 2, unsorted: 0), index));
    }

    [Fact]
    public void TheFirstColumnAfterThePartitionIdMayStartTheIntervals()
    {
        var partitioned = Keys() with { PartitionIdColumn = Id(1) };

        Assert.NotNull(CheckIntervals(Or(Using(1)), Intervals(1, 1), partitioned));
    }

    private static IndexStrategyState State(int conjuncts, double selectivity, int[]? implied = null) =>
        new()
        {
            SelectivityMap = new IndexStrategySelectivityMap(selectivity, conjuncts),
            Predicates = Enumerable.Range(0, conjuncts).Select(i => Info(2, i + 1)).ToList(),
            ImpliedFromOrder = new SortedSet<int>(implied ?? []),
        };

    private static IndexStrategyCardinalityEstimate Estimate(
        IndexStrategyState state,
        int[] conjuncts,
        IndexStrategyCardinalityFacts facts,
        bool filter = false,
        IReadOnlyList<IReadOnlyList<IReadOnlySet<int>?>?>? groups = null) =>
        IndexStrategyCardinality.Estimate(
            new IndexStrategyCardinalityQuery(
                new IndexStrategyTableFacts { StatisticsRows = 700, CardinalityObjectRows = 500 },
                state,
                groups ?? [],
                new IndexStrategyDerivationRequest(new SortedSet<int>(conjuncts), 0, filter)),
            facts);

    private static IndexStrategyCardinalityFacts CardinalityFacts(
        double full,
        double derived,
        double rows,
        IndexStrategyJoinedCardinality? join = null) =>
        new()
        {
            FullCardinality = full,
            DeterminingColumns = null,
            Derive = _ => new IndexStrategyDerivation(derived, rows),
            Join = join,
        };

    [Fact]
    public void TheFullPendingSetUsesTheMapValuesUnlessFiltered()
    {
        var state = State(2, 40);
        var facts = CardinalityFacts(5, 30, 90);

        Assert.Equal(new IndexStrategyCardinalityEstimate(5, 40), Estimate(state, [0, 1], facts));
        Assert.Equal(new IndexStrategyCardinalityEstimate(30, 90), Estimate(state, [0, 1], facts, filter: true));
    }

    [Theory]
    [InlineData(5.0, 30.0, 10.0, 30.0, 40.0)]
    [InlineData(50.0, 30.0, 90.0, 50.0, 90.0)]
    public void DerivedValuesAreAtLeastThoseOfTheFullSet(
        double full,
        double derived,
        double rows,
        double card,
        double tableRows) =>
        Assert.Equal(
            new IndexStrategyCardinalityEstimate(card, tableRows),
            Estimate(State(2, 40), [0], CardinalityFacts(full, derived, rows)));

    [Theory]
    [InlineData(1, 20.0, null, 100.0)]
    [InlineData(7, 20.0, null, 20.0)]
    [InlineData(7, 200.0, null, 100.0)]
    [InlineData(1, 20.0, 4.0, 25.0)]
    [InlineData(1, 20.0, 1000.0, 1.0)]
    [InlineData(1, 20.0, 1.0, 100.0)]
    public void AJoinedInputTakesTheSmallerCardinalityPerRow(
        int joinType,
        double alternate,
        double? joinedRows,
        double expected)
    {
        var join = new IndexStrategyJoinedCardinality(joinType, _ => alternate, joinedRows);

        Assert.Equal(expected, Estimate(State(2, 0), [0], CardinalityFacts(0, 100, 0, join)).Cardinality);
    }

    [Fact]
    public void RedundantAndImpliedConjunctsLeaveTheDerivedSet()
    {
        var derived = new List<int>();
        var facts = CardinalityFacts(0, 1, 0) with
        {
            Derive = request =>
            {
                derived.AddRange(request.Conjuncts);
                return new IndexStrategyDerivation(1, 0);
            },
            DeterminingColumns = new Dictionary<int, int> { [2] = 1 },
        };
        IReadOnlyList<IReadOnlyList<IReadOnlySet<int>?>?> groups =
            [null, null, [new SortedSet<int> { 0 }]];

        Estimate(State(4, 0, [1]), [0, 1, 2], facts, groups: groups);

        Assert.Equal([0], derived);
    }

    [Fact]
    public void AnEmptyWorkingSetReturnsTheTableValues()
    {
        var facts = CardinalityFacts(9, 9, 9) with { DeterminingColumns = new Dictionary<int, int> { [1] = 1 } };

        Assert.Equal(new IndexStrategyCardinalityEstimate(500, 700), Estimate(State(1, 0, [0]), [0], facts));
    }

    private static IndexStrategyPartitionFacts PartitionFacts(
        uint? simple = null,
        double evaluated = 0,
        bool outer = false,
        IndexStrategyOuterPartitionRange? range = null) =>
        new()
        {
            SimplePartitionCount = _ => simple,
            EvaluatedPartitionCount = _ => evaluated,
            HasOuterInput = outer,
            PartitionFunctionArgument = _ => Id(8),
            OuterValueRange = _ => range,
            CoveredByOuterReference = (_, _) => new IndexStrategyCoveredPartitions(3, 4),
        };

    private static IndexStrategyPartitionsUsed Partitions(
        IndexStrategyPartitionFacts facts,
        params IndexStrategyPredicateInfo[] predicates) =>
        IndexStrategyPartitionCosting.Compute(
            new IndexStrategyPartitionQuery(
                Owner(),
                predicates.Select(_ => Comparison(2, Table(1), Value(0x58, 0x18))).ToList(),
                predicates,
                Converted(),
                Id(1),
                10,
                new SortedSet<int>(Enumerable.Range(0, predicates.Length))),
            facts);

    [Fact]
    public void AnEqualityOnThePartitionColumnUsesOnePartition() =>
        Assert.Equal(new IndexStrategyPartitionsUsed(0, 1, 1.0), Partitions(PartitionFacts(), Info(3, 1), Info(2, 1)));

    [Theory]
    [InlineData(4u, 0.0, 4, 4.0)]
    [InlineData(null, 2.5, 3, 3.0)]
    [InlineData(null, -1.0, 0, 0.0)]
    [InlineData(null, double.NaN, 0, 0.0)]
    [InlineData(null, double.PositiveInfinity, -1, 4294967295.0)]
    public void APredicateCountsItsPartitions(uint? simple, double evaluated, int count, double fraction) =>
        Assert.Equal(
            new IndexStrategyPartitionsUsed(1, count, fraction),
            Partitions(PartitionFacts(simple, evaluated), Info(3, 1)));

    [Theory]
    [InlineData(false, null, null, 10)]
    [InlineData(true, 2u, 5u, 4)]
    [InlineData(true, null, null, 12)]
    public void AnOuterEqualityUsesTheMappedRange(bool outer, uint? low, uint? high, int count)
    {
        var range = new IndexStrategyOuterPartitionRange(low, high, 12);

        Assert.Equal(
            new IndexStrategyPartitionsUsed(2, count, 1.0),
            Partitions(PartitionFacts(outer: outer, range: range), Info(2, 1, 0x01)));
    }

    [Fact]
    public void AnOuterRangeAddsTheCoveredCounts() =>
        Assert.Equal(new IndexStrategyPartitionsUsed(3, 7, 5.0), Partitions(PartitionFacts(), Info(4, 1, 0x01)));

    [Fact]
    public void NoConjunctOnThePartitionColumnLeavesTheOutputsUnset() =>
        Assert.Equal(new IndexStrategyPartitionsUsed(-1, 0, 0.0), Partitions(PartitionFacts(), Info(2, 2)));
}
