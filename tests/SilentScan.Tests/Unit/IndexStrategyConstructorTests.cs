using SilentScan.Core.Optimizer.Engine.Rules;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class IndexStrategyConstructorTests
{
    private static ColRefId Id(int id) => new(id);

    private static ColRefSet Columns(params int[] ids) => ColRefSet.From(ids.Select(Id));

    private static IndexStrategyColumnRef Column(int id) => new(Id(id), 0x23);

    private static IndexStrategyConjunct Equality(int column) => new() { UsedColumns = [Column(column)] };

    private static IndexStrategyConstructorInput Input(IndexStrategyContext? context = null)
    {
        var index = new IndexStrategyIndexFacts(0);
        return new IndexStrategyConstructorInput(
            context ?? new IndexStrategyContext(),
            new IndexStrategyGetExpression(),
            new IndexStrategyTableFacts { Indexes = [index], BaseIndex = index, BookmarkColumn = Id(1), Rows = 8192 },
            new IndexStrategyRequirements { RequiredColumns = [Column(2)] },
            new StubAnalyser(),
            _ => new IndexStrategyIndexBuildResult(new IndexStrategyCoveringCandidate(5, 10, Columns(1, 2))))
        {
            PredicateConjuncts = [Equality(1)],
        };
    }

    [Fact]
    public void BuildsTheColumnSetsAndAccessPaths()
    {
        var state = IndexStrategyConstructor.Construct(Input());

        Assert.Equal(0, state.State);
        Assert.Equal(Columns(2), state.OutputColumns);
        Assert.Equal(Columns(1, 2), state.ReferencedColumns);
        Assert.Equal(Columns(1), state.Sets.SargableColumns);
        Assert.Equal(Columns(1), state.Sets.EqualityColumns);
        Assert.True(state.ReferencesBookmark);
        Assert.Equal([-1], state.ConjunctSources);
        Assert.Equal([0], state.SelectivityMap!.PendingConjuncts.ToList());
        Assert.Equal(-1, state.ClusteredBaseIndexPosition);
        Assert.Equal(0, state.Field88);
        Assert.NotNull(state.AccessPaths!.Candidates[0]);
        Assert.Null(state.MissingIndex);
    }

    [Fact]
    public void ImpliedConjunctsArePaddedAndRemovedFromTheMap()
    {
        var input = Input() with
        {
            ImpliedInequalities = (_, _) => [Equality(3)],
            OrderPreservingImplied = _ => [Equality(4)],
        };

        var state = IndexStrategyConstructor.Construct(input);

        Assert.Equal([-1, 0, 2], state.ConjunctSources);
        Assert.Equal([2], state.ImpliedFromOrder.ToList());
        Assert.Equal([0, 1], state.SelectivityMap!.PendingConjuncts.ToList());
        Assert.Equal([0], state.Sets.OriginalConjuncts.ToList());
    }

    [Fact]
    public void ASeekSpecificationStopsImpliedInequalitiesAndMultipleIntervals()
    {
        var input = Input() with
        {
            SeekSpecificationColumns = ColRefSet.Empty,
            ImpliedInequalities = (_, _) => throw new InvalidOperationException(),
        };

        var state = IndexStrategyConstructor.Construct(input);

        Assert.False(state.AnalyzesMultipleIntervals);
        Assert.Equal(1, state.AccessPaths!.IndexSetSizeLimit);
    }

    [Fact]
    public void ExplicitConjunctsReplaceThePredicateAndLimitReferencedColumns()
    {
        var input = Input() with
        {
            ExplicitConjuncts = [Equality(5), Equality(6)],
            ResidualConjuncts = new HashSet<int> { 1 },
        };

        var state = IndexStrategyConstructor.Construct(input);

        Assert.Equal(Columns(2, 6), state.ReferencedColumns);
        Assert.Equal(Columns(5, 6), state.Sets.SargableColumns);
    }

    [Fact]
    public void EveryEntryGateEndsInStateFour()
    {
        var input = Input();
        var index = input.Table.Indexes[0];
        IndexStrategyConstructorInput[] stopped =
        [
            input with { Get = input.Get with { NeedsRemap = true, RemapSucceeded = false } },
            input with { Context = new IndexStrategyContext { ForceSortAndRecompute = true } },
            input with { Table = input.Table with { FlagsD9 = 0x10 } },
            input with { Table = input.Table with { MandatoryColumns = null } },
            input with { Table = input.Table with { MandatoryColumns = [Id(9)] } },
            input with { Get = input.Get with { ForcedIndexIds = [0] } },
            input with { Get = input.Get with { Flags48 = 1 } },
            input with { Get = input.Get with { ForcedIndexIds = [1216000] } },
            input with { Requirements = input.Requirements with { HasDistributionRequirement = true } },
        ];

        Assert.All(stopped, item => Assert.Equal(4, IndexStrategyConstructor.Construct(item).State));
        Assert.Null(IndexStrategyConstructor.Construct(stopped[0]).AccessPaths);

        var clustered = index with { TypeBits = 4, StorageAnswersVirtual30 = false };
        var forced = input with
        {
            Context = new IndexStrategyContext { ForceSortAndRecompute = true },
            Table = input.Table with { BaseIndex = clustered, Indexes = [clustered] },
        };
        var state = IndexStrategyConstructor.Construct(forced);
        Assert.Equal(0, state.State);
        Assert.Equal(0, state.ClusteredBaseIndexPosition);
    }

    [Theory]
    [InlineData(100f, 1UL << 14, false)]
    [InlineData(50f, 1UL << 14, true)]
    [InlineData(50f, 1UL << 17, true)]
    [InlineData(50f, 1UL << 19, true)]
    [InlineData(50f, 1UL << 15, false)]
    [InlineData(float.NaN, 1UL << 14, true)]
    public void SamplingNeedsAHintBitAndAValueOtherThanOneHundred(float value, ulong flags, bool expected) =>
        Assert.Equal(
            expected,
            IndexStrategyConstructor.SamplesTable(new IndexStrategyTableHints { SampleValue = value, Flags = flags }));

    [Fact]
    public void CoveringAlignedScansNeedAColocatedColumnstoreInsertPlan()
    {
        var target = new IndexStrategyInsertTarget(1, 2) { Columnstore = true, ColocatedInsertPlanFound = true };
        var table = new IndexStrategyTableFacts { DatabaseId = 1, ObjectId = 2 };
        var context = new IndexStrategyContext
        {
            OptionBit = bit => bit == 93,
            Flags6A = 0x10,
            InsertTargets = new IndexStrategyInsertTargets { Entries = [target] },
        };

        Assert.True(IndexStrategyConstructor.ConsidersOnlyCoveringAlignedScans(context, table));
        Assert.False(IndexStrategyConstructor.ConsidersOnlyCoveringAlignedScans(context, table with { ObjectId = 3 }));
        Assert.False(IndexStrategyConstructor.ConsidersOnlyCoveringAlignedScans(context with { Flags6A = 0 }, table));
    }

    [Theory]
    [InlineData(false, 34, true)]
    [InlineData(true, 34, false)]
    [InlineData(false, 32, false)]
    public void Flag253NeedsOptionBit33(bool suppressed, int bits, bool expected)
    {
        var input = Input(new IndexStrategyContext { OptionBit = bit => bit < bits && bit == 33 }) with
        {
            SuppressesFlag253 = suppressed,
        };

        Assert.Equal(expected, IndexStrategyConstructor.Construct(input).Flag253);
    }

    [Fact]
    public void OptionBit300RunsTheMissingIndexSuggestion()
    {
        var input = Input(new IndexStrategyContext { OptionBit = bit => bit == 300 }) with
        {
            RuleContext = new IndexStrategyRuleContext(null),
            MissingIndex = new IndexStrategyMissingIndexInput
            {
                HasBaseIndex = true,
                IsHeap = true,
                BaseIndexPages = 100,
                TableCardinality = 8192,
                EqualityMatchingRows = 100,
                TableColumns = Columns(1, 2),
                KeyLength = _ => 8,
                RowLength = _ => 100,
            },
        };

        var suggestion = IndexStrategyConstructor.Construct(input).MissingIndex;

        Assert.NotNull(suggestion);
        Assert.Equal(Columns(1), suggestion.EqualityColumns);
        Assert.Equal(Columns(1, 2), suggestion.IncludedColumns);
        Assert.Equal(2, suggestion.Pages);
        Assert.Null(IndexStrategyConstructor.Construct(input with { RuleContext = null }).MissingIndex);
    }

    [Fact]
    public void TheCardinalityCacheIsPublishedThenReused()
    {
        var key = new object();
        var parent = new IndexStrategyExpression(0x20)
        {
            Arguments = [new IndexStrategyExpression(0xb) { Value70 = key }],
        };
        var first = IndexStrategyConstructor.Construct(
            Input() with { Parent = parent, RuleContext = new IndexStrategyRuleContext(null) });
        var cache = first.PublishedCache!;

        var second = IndexStrategyConstructor.Construct(
            Input() with { Parent = parent, RuleContext = new IndexStrategyRuleContext(cache) });
        var stale = IndexStrategyConstructor.Construct(
            Input() with { Parent = parent, RuleContext = new IndexStrategyRuleContext(cache with { IsValid = false }) });

        Assert.Same(cache.Map, second.SelectivityMap);
        Assert.Null(second.PublishedCache);
        Assert.NotSame(cache.Map, stale.SelectivityMap);
        Assert.Null(stale.PublishedCache);
    }

    [Fact]
    public void CacheKeysComeFromTheParentShape()
    {
        var filter = new object();
        var table = new object();
        var get = new IndexStrategyExpression(0xb) { Value70 = table };
        var select = new IndexStrategyExpression(0x20) { Value70 = filter, Arguments = [get] };
        var apply = new IndexStrategyExpression(0xe) { Arguments = [get, select] };

        Assert.Equal((filter, table), IndexStrategyConstructor.CacheKeys(apply));
        Assert.Equal(
            (null, table),
            IndexStrategyConstructor.CacheKeys(new IndexStrategyExpression(0xe) { Arguments = [select, get] }));
        Assert.Equal((null, table), IndexStrategyConstructor.CacheKeys(new IndexStrategyExpression(0x20) { Arguments = [get] }));
        Assert.Equal((null, null), IndexStrategyConstructor.CacheKeys(new IndexStrategyExpression(1) { Arguments = [get] }));
    }

    [Fact]
    public void WarningsAndSortOrderFollowTheirOptions()
    {
        var warnings = new List<IndexStrategySeekWarning>();
        var context = new IndexStrategyContext
        {
            OptionBit = bit => bit == 170,
            SeekWarnings = warnings,
            TraceFlag = flag => flag == 4119,
        };
        var conjunct = Equality(1) with { Arguments = [new IndexStrategyConvertingArgument(true, 1, "x")] };
        var input = Input(context) with { PredicateConjuncts = [conjunct] };

        var state = IndexStrategyConstructor.Construct(input);

        Assert.Equal([0], state.SelectivityOrder);
        Assert.Equal(8192, Assert.Single(warnings).TableRows);
    }

    private sealed class StubAnalyser : IIndexStrategyConjunctAnalyser
    {
        public IndexStrategyPredicateInfo GenerateRewritePredicates(
            IndexStrategyConjunct conjunct,
            int position,
            IndexStrategyPredicateInfo info) => info;

        public IndexStrategyPredicateInfo AnalyzeMultipleIntervals(
            IndexStrategyConjunct conjunct,
            int columnCount,
            IndexStrategyPredicateInfo info) => info with { Kind = 8 };

        public IndexStrategyPredicateInfo AnalyzeIntervalPredicate(
            IndexStrategyConjunct conjunct,
            IndexStrategyColumnRef column,
            IndexStrategyPredicateInfo info) => info with { Kind = 2, Column = column.Column.Value };
    }
}
