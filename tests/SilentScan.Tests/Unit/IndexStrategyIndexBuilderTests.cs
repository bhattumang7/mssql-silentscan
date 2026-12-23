using SilentScan.Core.Optimizer.Engine.Rules;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class IndexStrategyIndexBuilderTests
{
    private const ulong ForceScan = 1UL << 28;

    private static readonly double CardinalityMaximum = BitConverter.Int64BitsToDouble(0x5FEFFFFFFECD1186);

    private static ColRefId Id(int id) => new(id);

    private static ColRefSet Columns(params int[] ids) => ColRefSet.From(ids.Select(Id));

    private static IndexStrategyColumnRef Column(int id) => new(Id(id), 0x23);

    private static IndexStrategyConjunct On(int column, int kind, byte marks = 0, uint arity = 2) =>
        new() { UsedColumns = [Column(column)], OperatorId = kind * 1000 + marks, Arity = arity };

    private static IndexStrategyIndexFacts Index() =>
        new(1) { KeyColumns = [Id(1), Id(2)], CoveredColumns = Columns(1, 2), Pages = 100 };

    private static IndexStrategyPredicateInfo Interval(
        IndexStrategyConjunct conjunct,
        IndexStrategyColumnRef column,
        IndexStrategyPredicateInfo info) =>
        conjunct.OperatorId == 0x64
            ? info with { Kind = 2, Column = column.Column.Value }
            : info with
            {
                Kind = conjunct.OperatorId / 1000,
                Column = column.Column.Value,
                Marks = (byte)(info.Marks | (conjunct.OperatorId % 1000)),
            };

    private static IndexStrategyFilteredIndexFacts Filter(bool implied = false, bool residual = false) =>
        new()
        {
            FilterColumns = Columns(1),
            FilterLeavesResidualPredicate = residual,
            QueryImpliesFilter = implied,
            NormalizesToTrue = _ => implied,
            UnmatchedStopsStrategy = true,
        };

    private static IndexStrategyCardinalityFacts Card(double rows) =>
        new()
        {
            FullCardinality = rows,
            DeterminingColumns = null,
            Derive = _ => new IndexStrategyDerivation(rows, 1000),
            Join = null,
        };

    private static IndexStrategyIndexBuildCallees Callees() =>
        new()
        {
            SetOptions = new IndexStrategySetOptions(true, true, true, true, true, false),
            FilteredIndex = _ => Filter(residual: true),
            StorageAcceptsSeek = (_, _) => true,
            ColumnReferenceClass = _ => 0,
            ConvertedColumns = new IndexStrategyConvertedColumns(_ => null, _ => null),
            Intervals = new IndexStrategyIntervalFacts
            {
                Probe = _ => null,
                Extracts = _ => true,
                SortsAfterPrevious = (_, _) => true,
            },
            PagesTouchedRatio = _ => null,
            Sort = new IndexStrategySortFacts
            {
                OrderPreservingPremap = new Dictionary<int, int>(),
                MatchRequiredOrder = (_, _) => new IndexStrategyOrderMatch(true, false),
                SupportsReverseScan = _ => true,
            },
            Cardinality = Card(50),
            Partitions = new IndexStrategyPartitionFacts
            {
                SimplePartitionCount = _ => 3,
                EvaluatedPartitionCount = _ => 0,
                HasOuterInput = false,
                PartitionFunctionArgument = _ => null,
                OuterValueRange = _ => null,
                CoveredByOuterReference = (_, _) => new IndexStrategyCoveredPartitions(0, 0),
            },
        };

    private static IndexStrategyConstructorInput Input(
        IndexStrategyIndexFacts index,
        params IndexStrategyConjunct[] conjuncts) =>
        new(
            new IndexStrategyContext(),
            new IndexStrategyGetExpression(),
            new IndexStrategyTableFacts
            {
                Indexes = [index],
                StatisticsRows = 700,
                CardinalityObjectRows = 500,
            },
            new IndexStrategyRequirements { RequiredColumns = [Column(2)] })
        {
            IntervalPredicate = Interval,
            PredicateConjuncts = conjuncts,
            Callees = Callees(),
            Selectivity = 1000,
        };

    private static IndexStrategyCoveringCandidate? Candidate(IndexStrategyConstructorInput input) =>
        IndexStrategyConstructor.Construct(input).AccessPaths!.Candidates[0];

    private static List<int> Numbers(IReadOnlySet<int>? set) => set is null ? [] : set.Order().ToList();

    [Fact]
    public void AnEqualityOnTheLeadingKeyIsASeek()
    {
        var candidate = Candidate(Input(Index(), On(1, 2)))!;

        Assert.Equal(5, candidate.Flags);
        Assert.Equal(0, candidate.Kind);
        Assert.Equal(1, candidate.PrefixLength);
        Assert.Equal([0], Numbers(candidate.SeekConjuncts));
        Assert.Null(candidate.ResidualConjuncts);
        Assert.Null(candidate.CoveredConjuncts);
        Assert.Equal(Columns(1, 2), candidate.Provides);
        Assert.Equal(50, candidate.SeekCardinality);
        Assert.Equal(1000, candidate.TableRows);
        Assert.Equal(0.1, candidate.SelectivityFraction, 12);
        Assert.Equal(11, candidate.Cost);
        Assert.Equal(CardinalityMaximum, candidate.MultipleSeekCardinality);
        Assert.Equal(1.0, candidate.PagesTouchedRatio);
        Assert.Equal(-1, candidate.FirstPartitionValue);
        Assert.Equal(0, candidate.SecondPartitionValue);
        Assert.Equal(0.0, candidate.PartitionFraction);
    }

    [Fact]
    public void WithoutASeekTheTableFiguresAreUsed()
    {
        var candidate = Candidate(Input(Index(), On(2, 2)))!;

        Assert.Null(candidate.SeekConjuncts);
        Assert.Equal([0], Numbers(candidate.ResidualConjuncts));
        Assert.Equal(500, candidate.SeekCardinality);
        Assert.Equal(700, candidate.TableRows);
        Assert.Equal(1.0, candidate.SelectivityFraction);
        Assert.Equal(100, candidate.Cost);
    }

    [Theory]
    [InlineData(100L, 0.0, 500.0, 1L)]
    [InlineData(100L, 50.0, 0.0, 1L)]
    [InlineData(0L, 50.0, 500.0, 1L)]
    [InlineData(100L, 1000.0, 500.0, 100L)]
    public void SeekPagesAreTheSmallerEstimate(long pages, double card, double total, long expected)
    {
        var input = Input(Index() with { Pages = pages }, On(1, 2));
        input = input with
        {
            Table = input.Table with { CardinalityObjectRows = total },
            Callees = Callees() with { Cardinality = Card(card) },
        };

        Assert.Equal(expected, Candidate(input)!.Cost);
    }

    [Fact]
    public void ABoundOnTheNextKeyColumnExtendsTheSeek()
    {
        var one = Candidate(Input(Index(), On(1, 2), On(2, 3, 0x10)))!;
        var two = Candidate(Input(Index(), On(1, 2), On(2, 3, 0x10), On(2, 4, 0x10)))!;
        var plain = Candidate(Input(Index(), On(1, 2), On(2, 3, 0x80)))!;
        var multiple = Candidate(Input(Index(), On(1, 2), On(2, 9, 0x20)))!;

        Assert.Equal(4, one.Kind);
        Assert.Equal([0, 1], Numbers(one.SeekConjuncts));
        Assert.Equal(5, two.Kind);
        Assert.Equal([0, 1, 2], Numbers(two.SeekConjuncts));
        Assert.Equal(1, plain.Kind);
        Assert.Equal(5, multiple.Kind);
    }

    [Theory]
    [InlineData(3, 3)]
    [InlineData(4, 4)]
    [InlineData(9, 3)]
    [InlineData(3, 9)]
    public void OnlyOneBoundOfEachSideIsTaken(int first, int second)
    {
        var candidate = Candidate(Input(Index(), On(1, 2), On(2, first, 0x10), On(2, second, 0x10)))!;

        Assert.Equal([0, 1], Numbers(candidate.SeekConjuncts));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public void ARangeMarkOnAnOtherColumnNeedsTheSwitches(bool configuration, bool trace, bool taken)
    {
        var input = Input(Index(), On(1, 2), On(2, 6), On(2, 3, 0x10));
        input = input with
        {
            Context = new IndexStrategyContext
            {
                ConfigurationByte202High = configuration,
                TraceFlag = flag => trace && flag == 4119,
            },
        };

        Assert.Equal(taken, Numbers(Candidate(input)!.SeekConjuncts).Contains(2));
    }

    [Fact]
    public void RequiredSeekMarksRejectTheMultipleMark()
    {
        var input = Input(Index(), On(1, 2), On(2, 3, 0x20));
        input = input with { Requirements = input.Requirements with { SeekMarksRequired = true } };

        Assert.Equal([0], Numbers(Candidate(input)!.SeekConjuncts));
    }

    [Theory]
    [InlineData(1u, false)]
    [InlineData(2u, true)]
    public void TooFewSeekColumnsForTheHintDropTheIndex(uint hintValue, bool stopped)
    {
        var input = Input(Index(), On(1, 2)) with
        {
            Get = new IndexStrategyGetExpression
            {
                ForcedIndexIds = [1],
                Hints = new IndexStrategyTableHints { Value30 = hintValue },
            },
        };

        var state = IndexStrategyConstructor.Construct(input);

        Assert.Equal(stopped, state.AccessPaths!.Stopped);
        Assert.Equal(stopped, state.AccessPaths.Candidates[0] is null);
    }

    [Fact]
    public void AForceScanHintNeedsACoveringIndexAndNoSeek()
    {
        var get = new IndexStrategyGetExpression { Hints = new IndexStrategyTableHints { Flags = ForceScan } };
        var covered = Candidate(Input(Index(), On(1, 2)) with { Get = get })!;
        var missing = Candidate(Input(Index() with { CoveredColumns = Columns(1) }, On(1, 2)) with { Get = get });

        Assert.Null(covered.SeekConjuncts);
        Assert.Equal([0], Numbers(covered.ResidualConjuncts));
        Assert.Null(missing);
    }

    [Fact]
    public void TheNoLevelOneReferenceFlagNeedsACoveringIndex()
    {
        var input = Input(Index() with { CoveredColumns = Columns(1) }, On(1, 2));

        Assert.NotNull(Candidate(input));
        Assert.Null(Candidate(input with { Context = new IndexStrategyContext { Flags69 = 8 } }));
    }

    [Fact]
    public void HiddenAndUnusableIndexesAreRejected()
    {
        var hidden = Index() with { SecondTypeBits = 0x80 };
        var unusable = Input(Index(), On(1, 2));
        unusable = unusable with { Table = unusable.Table with { UnavailableColumns = Columns(2) } };

        Assert.Null(Candidate(Input(hidden, On(1, 2))));
        Assert.NotNull(Candidate(Input(hidden, On(1, 2)) with
        {
            Get = new IndexStrategyGetExpression { ForcedIndexIds = [1] },
        }));
        Assert.Null(Candidate(unusable));
    }

    [Theory]
    [InlineData(true, 100.0, true)]
    [InlineData(true, 64.0, false)]
    [InlineData(false, 100.0, false)]
    public void AnUnmatchedFilteredColumnstoreIndexIsKeptAsAStrategy(bool flag253, double selectivity, bool kept)
    {
        var index = Index() with { HasFilter = true, TypeBits = 2 };
        var input = Input(index, On(1, 2)) with
        {
            Context = new IndexStrategyContext { OptionBit = bit => flag253 && bit == 33 },
            Selectivity = selectivity,
        };

        var state = IndexStrategyConstructor.Construct(input);

        Assert.Null(state.AccessPaths!.Candidates[0]);
        Assert.Equal(kept, state.FilteredStrategy is not null);
    }

    [Fact]
    public void FilteredIndexesUseTheMatcherAndTheSetOptions()
    {
        var index = Index() with { HasFilter = true, FilteredRows = 200 };
        var input = Input(index, On(1, 2));
        var matched = input with { Callees = Callees() with { FilteredIndex = _ => Filter(implied: true) } };
        var parameter = On(1, 2) with { UsedColumns = [Column(1), new IndexStrategyColumnRef(Id(9), 0x3f)] };
        var stopping = Input(index, parameter) with { Callees = Callees() with { FilteredIndex = _ => Filter() } };

        var candidate = Candidate(matched)!;

        Assert.True(candidate.HasFilter);
        Assert.Equal([0], Numbers(candidate.CoveredConjuncts));
        Assert.Equal(0.25, candidate.SelectivityFraction, 12);
        Assert.Null(Candidate(matched with
        {
            Callees = matched.Callees! with
            {
                SetOptions = new IndexStrategySetOptions(true, true, true, true, true, true),
            },
        }));
        Assert.Equal(4, IndexStrategyConstructor.Construct(stopping).State);
    }

    [Fact]
    public void BuildingWithoutTheEngineFactsFails() =>
        Assert.Throws<InvalidOperationException>(() => Candidate(Input(Index(), On(1, 2)) with { Callees = null }));

    [Theory]
    [InlineData(false, 1000.0, true)]
    [InlineData(true, 20.0, false)]
    [InlineData(true, 40.0, true)]
    public void MultipleSeeksAreBoundedByTheProductLimit(bool limited, double rows, bool taken)
    {
        var input = Input(Index(), On(1, 5, 0, 3));
        input = input with
        {
            Context = new IndexStrategyContext { LimitsDisjunctProduct = limited },
            Table = input.Table with { CardinalityObjectRows = rows },
        };

        Assert.Equal(taken, Candidate(input)!.SeekConjuncts is not null);
    }

    [Fact]
    public void TheProductLimitRisesToSixtyFourUnderForceSeek()
    {
        var context = new IndexStrategyContext { LimitsDisjunctProduct = true };
        var table = new IndexStrategyTableFacts { CardinalityObjectRows = 20 };
        var forced = new IndexStrategyTableHints { Value30 = 1 };

        Assert.Equal(2u, IndexStrategySeekPrefix.DisjunctProductLimit(context, table, null));
        Assert.Equal(64u, IndexStrategySeekPrefix.DisjunctProductLimit(context, table, forced));
        Assert.Equal(64u, IndexStrategySeekPrefix.DisjunctProductLimit(new IndexStrategyContext(), table, null));
        Assert.Equal(
            uint.MaxValue,
            IndexStrategySeekPrefix.DisjunctProductLimit(context, table with { CardinalityObjectRows = 1e20 }, null));
    }

    [Theory]
    [InlineData(true, 0UL, false, false, true)]
    [InlineData(false, ForceScan, false, false, true)]
    [InlineData(false, 0UL, true, true, true)]
    [InlineData(false, 0UL, true, false, false)]
    [InlineData(false, 0UL, false, true, false)]
    public void SeekIsDisallowedBySamplingForceScanOrTheThreadOnPartitions(
        bool samples,
        ulong flags,
        bool thread,
        bool partitioned,
        bool expected) =>
        Assert.Equal(
            expected,
            IndexStrategySeekPrefix.DisallowsSeek(
                new IndexStrategyContext { ThreadDisallowsPartitionedSeek = thread },
                Index() with { HasPartitionScheme = partitioned },
                new IndexStrategyTableHints { Flags = flags },
                samples));

    [Fact]
    public void ADisallowedPartitionedIndexStillSeeksThePartitionColumn()
    {
        var input = Input(Index() with { HasPartitionScheme = true }, On(1, 2), On(2, 2)) with
        {
            Context = new IndexStrategyContext { ThreadDisallowsPartitionedSeek = true },
        };

        var candidate = Candidate(input)!;

        Assert.Equal(1, candidate.PrefixLength);
        Assert.Equal([0], Numbers(candidate.SeekConjuncts));
    }

    [Fact]
    public void AnUnfixedPartitionColumnIsSkippedAndAsksForPartitions()
    {
        var input = Input(
            Index() with { HasPartitionScheme = true, PartitionSchemeArgument = 7 },
            On(2, 2),
            On(1, 3, 0x80));

        var candidate = Candidate(input)!;

        Assert.Equal(7, candidate.Flags);
        Assert.Equal(2, candidate.PrefixLength);
        Assert.Equal([0, 1], Numbers(candidate.SeekConjuncts));
        Assert.Equal(1, candidate.Kind);
        Assert.Equal(1, candidate.FirstPartitionValue);
        Assert.Equal(3, candidate.SecondPartitionValue);
        Assert.Equal(3.0, candidate.PartitionFraction);
    }

    [Fact]
    public void ASecondEqualityConjunctCostsItsOwnCardinality()
    {
        var input = Input(Index(), On(1, 2, 0x02)) with
        {
            Callees = Callees() with { Cardinality = Card(10) },
        };

        Assert.Equal(10, Candidate(input)!.MultipleSeekCardinality);
        Assert.Equal(
            CardinalityMaximum,
            Candidate(input with { Context = new IndexStrategyContext { ConfigurationByte12BHigh = true } })!
                .MultipleSeekCardinality);
        Assert.Equal(
            CardinalityMaximum,
            Candidate(input with { Context = new IndexStrategyContext { TraceFlag = flag => flag == 2399 } })!
                .MultipleSeekCardinality);
    }

    [Fact]
    public void ASeekSpecificationAsksForThePagesTouchedRatio()
    {
        var comparison = new IndexStrategyConjunct
        {
            UsedColumns = [Column(1)],
            OperatorId = 0x64,
            ComparisonType = 2,
            Values =
            [
                new IndexStrategyOperand(0x63) { Column = Column(1), UsedColumns = Columns(1) },
                new IndexStrategyOperand(0x63) { Column = Column(8) with { OwnedByTable = false } },
            ],
        };
        var requested = new List<ColRefId>();
        var input = Input(Index(), comparison) with
        {
            SeekSpecificationColumns = ColRefSet.Empty,
            Callees = Callees() with
            {
                PagesTouchedRatio = request =>
                {
                    requested.Add(request.CompareOperand);
                    return 0.5;
                },
            },
        };

        var candidate = Candidate(input)!;

        Assert.Equal(1, candidate.Flags);
        Assert.Equal(0.5, candidate.PagesTouchedRatio);
        Assert.Equal([Id(8)], requested);
    }

    [Fact]
    public void AnUnsortedResultClearsTheUsableBit()
    {
        var callees = Callees();
        var input = Input(Index(), On(1, 2)) with
        {
            Requirements = new IndexStrategyRequirements { RequiredColumns = [Column(2)], RequiredOrderCount = 1 },
            Callees = callees with
            {
                Sort = callees.Sort with { MatchRequiredOrder = (_, _) => new IndexStrategyOrderMatch(false, false) },
            },
        };

        Assert.False(Candidate(input)!.IsUsable);
    }

    [Fact]
    public void ComputedColumnsWithAvailableInputsAreProvided()
    {
        var input = Input(Index(), On(1, 2));
        var table = input.Table with
        {
            ComputedInputs =
            [
                new IndexStrategyComputedInput(Id(5), Columns(1)),
                new IndexStrategyComputedInput(Id(6), Columns(9)),
                new IndexStrategyComputedInput(Id(7), null),
            ],
        };
        var based = input with
        {
            Table = table with { BaseIndex = new IndexStrategyIndexFacts(0) { CoveredColumns = Columns(5) } },
            Context = new IndexStrategyContext { Flags5C = 0x1000 },
        };

        Assert.Equal(Columns(1, 2, 5, 7), Candidate(input with { Table = table })!.Provides);
        Assert.Equal(Columns(1, 2, 7), Candidate(based)!.Provides);
    }

    [Fact]
    public void AnOrderPreservingImpliedConjunctIsNotCovered()
    {
        var input = Input(Index(), On(2, 1)) with { OrderPreservingImplied = _ => [On(2, 1)] };

        Assert.Equal([0], Numbers(Candidate(input)!.ResidualConjuncts));
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(0, true)]
    public void SeeksOnlyOnImpliedConjunctsOutsideTheResidualSetAreDropped(int residual, bool kept)
    {
        var input = Input(Index(), On(3, 2), On(3, 2)) with
        {
            ExplicitConjuncts = [On(3, 2), On(3, 2)],
            ResidualConjuncts = new HashSet<int> { residual },
            ImpliedInequalities = (_, _) => [On(1, 2)],
        };

        Assert.Equal(kept, Candidate(input)!.SeekConjuncts is not null);
    }

    [Fact]
    public void ADisjunctionThatSeeksTakesKindTwo()
    {
        var disjunction = new IndexStrategyConjunct
        {
            UsedColumns = [Column(1), Column(2)],
            OperatorId = 0x59,
            LogicalKind = 2,
            Operands = [new IndexStrategyConjunct { OperatorId = 0x64 }, new IndexStrategyConjunct { OperatorId = 0x64 }],
        };
        var input = Input(Index(), disjunction) with
        {
            Callees = Callees() with
            {
                Intervals = new IndexStrategyIntervalFacts
                {
                    Probe = _ => new IndexStrategyIntervalProbe(0, 1),
                    Extracts = _ => true,
                    SortsAfterPrevious = (_, _) => true,
                },
            },
        };

        var candidate = Candidate(input)!;

        Assert.Equal(2, candidate.Kind);
        Assert.Equal([0], Numbers(candidate.SeekConjuncts));
    }
}
