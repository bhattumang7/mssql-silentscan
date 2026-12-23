using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Optimizer.Engine.Rules;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class IndexStrategyPlanTests
{
    private static readonly SqlType Int = new(SqlTypeCategory.Int);

    private static readonly CatalogIndex Clustered =
        new("PK_T", CatalogIndexKind.PrimaryKey, true, ["A"], [], IsClustered: true, IndexId: 1);

    private static readonly CatalogIndex OnB = new("IX_B", CatalogIndexKind.Index, false, ["B"], []);

    private static readonly CatalogIndex OnC = new("IX_C", CatalogIndexKind.Index, false, ["C"], []);

    private sealed record Fixture(IndexStrategyPlanInput Input, ColRefId A, ColRefId B, ColRefId C);

    private static IndexStrategyCoveringCandidate Candidate(
        ColRefSet provides,
        int[]? seek = null,
        int[]? residual = null,
        int[]? covered = null) =>
        new(5, 10, provides)
        {
            SeekConjuncts = seek is null ? null : new SortedSet<int>(seek),
            ResidualConjuncts = residual is null ? null : new SortedSet<int>(residual),
            CoveredConjuncts = covered is null ? null : new SortedSet<int>(covered),
        };

    private static Fixture Build(Func<ColRefId, ColRefId, ColRefId, IndexStrategyCoveringCandidate?[]> candidates)
    {
        CatalogColumn[] columns =
        [
            new("A", Int, false, false, false, false),
            new("B", Int, true, false, false, false),
            new("C", Int, true, false, false, false),
        ];
        var table = new CatalogTable("dbo", "T", CatalogTableKind.Table, columns, [Clustered, OnB, OnC], "dbo.T", 0, RowCount: 100000);
        var colRefs = new ColRefTable();
        var a = colRefs.AllocateBaseColumn(table, columns[0]);
        var b = colRefs.AllocateBaseColumn(table, columns[1]);
        var c = colRefs.AllocateBaseColumn(table, columns[2]);
        var five = new ScaConst(5, Int, false);
        IndexStrategyPlanConjunct[] conjuncts =
        [
            new(new ScaComp(ComparisonOperator.Equal, new ScaColRef(b), five), ColRefSet.Singleton(b)),
            new(new ScaComp(ComparisonOperator.Equal, new ScaColRef(c), five), ColRefSet.Singleton(c)),
        ];
        var input = new IndexStrategyPlanInput(
            table,
            [
                new IndexStrategyPlanIndex(Clustered, ColRefSet.From([a, b, c])),
                new IndexStrategyPlanIndex(OnB, ColRefSet.From([a, b])),
                new IndexStrategyPlanIndex(OnC, ColRefSet.From([a, c])),
            ],
            candidates(a, b, c),
            conjuncts,
            ColRefSet.From([a, b, c]),
            [a],
            colRefs,
            new IndexStrategyPlanEstimates(100000.0, 1000.0, 20, set => set.Count == 1 ? 100.0 : 7.0),
            new CostModelContext(1, 5, 8589934592.0));
        var catalog = new DatabaseCatalog { CompatibilityLevel = 160 };
        catalog.AddOrReplace(table);
        var memo = new EngineMemo(colRefs, catalog);
        var options = CardinalityModelOptions.New(160);
        var get = new RelGet(
            table,
            "T",
            EquatableList.Of(a, b, c),
            EquatableList.Of(new ColumnBinding("A", a), new ColumnBinding("B", b), new ColumnBinding("C", c)));
        var groupId = memo.InsertRelOp(get, options);
        var context = JoinIdxSearch.Context(
            memo,
            groupId,
            new SearchSettings(options, input.CostContext),
            new RequiredProperties(EquatableList<ColRefSortKey>.Empty, false));
        return new Fixture(input with { ImplementJoin = new IndexStrategyJoinSearch(context, groupId).Implement }, a, b, c);
    }

    private static IndexStrategyCoveringCandidate?[] SeekOnB(ColRefId a, ColRefId b, ColRefId c) =>
        [null, Candidate(ColRefSet.From([a, b]), seek: [0]), Candidate(ColRefSet.From([a, c]), seek: [1])];

    private static PhysicalPlanNode Assemble(Fixture fixture, params int[] ordinals) =>
        new IndexStrategyPlanAssembler(fixture.Input).Assemble(ordinals).Plan!;

    [Fact]
    public void AMissingColumnIsFetchedAndTheRemainingPredicateFiltersAboveTheLookup()
    {
        var plan = Assemble(Build(SeekOnB), 1);

        Assert.Equal(PhysicalOperatorKind.Filter, plan.Kind);
        var lookup = Assert.Single(plan.Children);
        Assert.Equal(PhysicalOperatorKind.NestedLoopsJoin, lookup.Kind);
        Assert.Equal(PhysicalOperatorKind.IndexSeek, lookup.Children[0].Kind);
        Assert.Equal(PhysicalOperatorKind.KeyLookup, lookup.Children[1].Kind);
        Assert.NotNull(plan.Details.Predicate);
        Assert.Equal(100.0, lookup.Children[0].EstimatedRows);
        Assert.Equal(7.0, plan.EstimatedRows);
    }

    [Fact]
    public void AnIndexWithoutASeekSetIsScanned()
    {
        var fixture = Build((a, b, c) => [Candidate(ColRefSet.From([a, b, c]), residual: [0, 1]), null, null]);

        var plan = Assemble(fixture, 0);

        Assert.Equal(PhysicalOperatorKind.ClusteredIndexScan, plan.Kind);
        Assert.NotNull(plan.Details.Predicate);
        Assert.Equal(7.0, plan.EstimatedRows);
    }

    [Fact]
    public void CoveredConjunctsLeaveTheResidual()
    {
        var fixture = Build((a, b, c) => [Candidate(ColRefSet.From([a, b, c]), seek: [0], residual: [1], covered: [1]), null, null]);

        var plan = new IndexStrategyPlanAssembler(fixture.Input).IndexPlan(0, fixture.Input.RequiredColumns);

        Assert.Equal(PhysicalOperatorKind.ClusteredIndexSeek, plan.Kind);
    }

    [Fact]
    public void AnEmptyResidualCopiedForTheCoveredSetKeepsItsSelect()
    {
        var fixture = Build((a, b, c) => [Candidate(ColRefSet.From([a, b, c]), seek: [0], residual: [1], covered: [0]), null, null]);
        var assembler = new IndexStrategyPlanAssembler(fixture.Input with { AppliedConjuncts = new SortedSet<int> { 1 } });

        var plan = assembler.IndexPlan(0, fixture.Input.RequiredColumns);

        Assert.Equal(PhysicalOperatorKind.Filter, plan.Kind);
        Assert.Null(plan.Details.Predicate);
    }

    [Fact]
    public void AnEmptyResidualWithoutACoveredSetIsDropped()
    {
        var fixture = Build((a, b, c) => [Candidate(ColRefSet.From([a, b, c]), seek: [0], residual: [1]), null, null]);
        var assembler = new IndexStrategyPlanAssembler(fixture.Input with { AppliedConjuncts = new SortedSet<int> { 1 } });

        var plan = assembler.IndexPlan(0, fixture.Input.RequiredColumns);

        Assert.Equal(PhysicalOperatorKind.ClusteredIndexSeek, plan.Kind);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void TwoIndexesBecomeAJoinOnTheLocator(bool nonNull, bool nullSafe)
    {
        var fixture = Build(SeekOnB);
        var input = fixture.Input with { NonNullJoinColumns = nonNull ? ColRefSet.Singleton(fixture.A) : ColRefSet.Empty };

        var result = new IndexStrategyPlanAssembler(input).Assemble([1, 2]);

        var join = Assert.IsType<IndexStrategyJoinIdx>(result.Expression);
        Assert.IsType<IndexStrategyAccess>(join.Left);
        Assert.IsType<IndexStrategyAccess>(join.Right);
        Assert.Equal(new JoinColPredicate(fixture.A, fixture.A, ComparisonOperator.Equal, nullSafe), Assert.Single(join.Predicates));
        Assert.Equal(7.0, join.Rows);
        Assert.Contains(result.Plan!.Kind, new[] { PhysicalOperatorKind.HashJoin, PhysicalOperatorKind.MergeJoin });
        Assert.All(result.Plan.Children, static child => Assert.Equal(
            PhysicalOperatorKind.IndexSeek,
            child.Kind == PhysicalOperatorKind.Sort ? child.Children[0].Kind : child.Kind));
    }

    [Fact]
    public void AnIndexJoinWithoutLocatorNullabilityStops() =>
        Assert.Throws<NotSupportedException>(() => new IndexStrategyPlanAssembler(Build(SeekOnB).Input).Assemble([1, 2]));

    [Fact]
    public void AComputedColumnProvidedByTheIndexAddsComputeCost()
    {
        var fixture = Build((a, b, c) => [null, Candidate(ColRefSet.From([a, b, c]), seek: [0]), null]);
        var plain = new IndexStrategyPlanAssembler(fixture.Input).IndexPlan(1, fixture.Input.RequiredColumns);
        var computed = fixture.Input with
        {
            ComputedColumns = ColRefSet.Singleton(fixture.C),
        };

        var plan = new IndexStrategyPlanAssembler(computed).IndexPlan(1, fixture.Input.RequiredColumns);

        Assert.True(plan.Cost.SubtreeCost > plain.Cost.SubtreeCost);
    }

    [Fact]
    public void ADeferringCallerReceivesTheResidualTheLookupFlagAndTheOuterJoinRows()
    {
        var fixture = Build(SeekOnB);
        var input = fixture.Input with { HasOuterExpression = true, OuterJoinRows = _ => 42.0 };

        var result = new IndexStrategyPlanAssembler(input).Assemble([1], defersResidual: true, defersLookup: true);

        Assert.Equal(PhysicalOperatorKind.IndexSeek, result.Plan!.Kind);
        Assert.True(result.NeedsLookup);
        Assert.Equal(input.Conjuncts[1].Predicate, result.DeferredResidual);
        Assert.Equal(42.0, result.OuterJoinRows);
    }

    [Fact]
    public void AnOuterExpressionWithoutACardinalityStops()
    {
        var assembler = new IndexStrategyPlanAssembler(Build(SeekOnB).Input with { HasOuterExpression = true });

        Assert.Throws<NotSupportedException>(() => assembler.Assemble([1], defersResidual: true));
    }

    [Fact]
    public void TheSeekFormReplacesTheConjunctOnlyForSeeks()
    {
        var fixture = Build(SeekOnB);
        var form = new ScaIsNull(new ScaColRef(fixture.B), false);
        IndexStrategyPlanConjunct[] conjuncts = [fixture.Input.Conjuncts[0] with { SeekForm = form }, fixture.Input.Conjuncts[1]];
        var assembler = new IndexStrategyPlanAssembler(fixture.Input with { Conjuncts = conjuncts });

        Assert.Equal(form, assembler.Predicate(new SortedSet<int> { 0 }, seekForm: true, out var used));
        Assert.Equal(conjuncts[0].Predicate, assembler.Predicate(new SortedSet<int> { 0 }, seekForm: false, out _));
        Assert.Equal(ColRefSet.Singleton(fixture.B), used);
    }

    [Fact]
    public void TheSourceSortsAnUnorderedSolutionAndThenOffersTheIndexJoin()
    {
        var fixture = Build((a, b, c) =>
        [
            Candidate(ColRefSet.From([a, b, c]), residual: [0, 1]),
            Candidate(ColRefSet.From([a, b]), seek: [0]) with { Flags = 4 },
            Candidate(ColRefSet.From([a, c]), seek: [1]),
        ]);
        var selection = new IndexStrategySelection([1, 2], 2, 0, 0, true) { IsOptimal = true };
        var source = new IndexStrategyPlanSource(
            new IndexStrategyPlanAssembler(fixture.Input with { NonNullJoinColumns = ColRefSet.Empty }),
            selection,
            new IndexStrategyPlanSourceOptions { SortOrder = [new SortKey("A")] });
        var solutions = new IndexStrategySolutions<PhysicalPlanNode>(source);

        Assert.True(solutions.BuildNext(callerHandlesRemap: false, out var plan, out var ordinal));
        Assert.Equal(0, ordinal);
        Assert.Equal(PhysicalOperatorKind.Sort, plan!.Kind);
        Assert.Equal(PhysicalOperatorKind.ClusteredIndexScan, plan.Children[0].Kind);
        Assert.True(solutions.BuildNext(callerHandlesRemap: false, out var joined, out _));
        Assert.NotNull(joined);
    }

    private static IndexStrategySelectionInput Selection(
        double baseRows,
        double firstRows,
        int[]? baseSeek,
        double lookupRows = 10000.0)
    {
        var b = new ColRefId(1);
        var c = new ColRefId(2);
        IndexStrategyIndexFacts[] indexes =
        [
            new(1) { TypeBits = 4 },
            new(2),
            new(3),
        ];
        return new IndexStrategySelectionInput(
            indexes,
            [
                Candidate(ColRefSet.From([b, c]), seek: baseSeek) with { Cost = 1000, SeekCardinality = baseRows },
                Candidate(ColRefSet.Singleton(b), seek: [0]) with { Cost = 10, SeekCardinality = firstRows },
                Candidate(ColRefSet.Singleton(c), seek: [1], residual: [0]) with { Cost = 20, SeekCardinality = 500.0 },
            ],
            ColRefSet.From([b, c]),
            2,
            1000.0,
            100,
            160,
            0,
            (_, _) => lookupRows)
        {
            BaseIndex = indexes[0],
        };
    }

    [Theory]
    [InlineData(2089.0, 2)]
    [InlineData(2090.0, 0)]
    public void ASeekingIndexMustBeatTheBudgetOfTenPagesPlusRowsPlusOneHundred(double lookupRows, int seeks)
    {
        var selection = IndexStrategyPlanSelection.Intersection(Selection(5000.0, 500.0, null, lookupRows));

        Assert.Equal(seeks, selection.SeekCount);
    }

    [Fact]
    public void TheCoveringSearchFillsTheChoiceWhenNoSeekPays()
    {
        var selection = IndexStrategyPlanSelection.Intersection(Selection(5000.0, 500.0, null));

        Assert.Equal(0, selection.BasePosition);
        Assert.False(selection.OffersBase);
        Assert.Equal(2, selection.ChosenCount);
        Assert.Equal(0, selection.SeekCount);
        Assert.Equal([1, 2], selection.Chosen);
    }

    [Fact]
    public void ASingleIndexTableStopsSeekingAfterOneIndex()
    {
        var input = Selection(5000.0, 5.0, null) with { TableFlagsD2 = 2, CompatibilityLevel = 100 };

        var selection = IndexStrategyPlanSelection.Intersection(input);

        Assert.Equal(1, selection.SeekCount);
        Assert.Equal(2, selection.ChosenCount);
    }

    [Theory]
    [InlineData(1000.0, 5.0, false)]
    [InlineData(1000.0, 200.0, true)]
    [InlineData(60.0, 5.0, true)]
    [InlineData(600.0, 64.0, true)]
    public void ASelectiveChosenIndexDemotesTheClusteredSolution(double baseRows, double firstRows, bool offered)
    {
        var selection = IndexStrategyPlanSelection.Intersection(Selection(baseRows, firstRows, [0]));

        Assert.Equal(offered, selection.OffersBase);
    }

    [Fact]
    public void ForbiddingIntersectionKeepsOneIndex()
    {
        var selection = IndexStrategyPlanSelection.Intersection(Selection(5000.0, 5.0, null) with { SingleIndexOnly = true });

        Assert.Equal(1, selection.ChosenCount);
        Assert.Equal(1, selection.SeekCount);
    }

    private static IndexStrategySeekSelection Seeks(IndexStrategyCoveringCandidate first, IndexStrategyCoveringCandidate second, bool aligned = false)
    {
        var input = Selection(1.0, 1.0, null, 100.0) with
        {
            Candidates = [null, first, second],
            Indexes = [new(1), new(2) { PartitionsAlignedWithBase = false }, new(3)],
            AlignedCoveringOnly = aligned,
        };
        return IndexStrategyPlanSeekSelection.Select(
            input,
            new IndexStrategySeekSelectionRequest(2100, null, [1, 2], input.RequiredColumns));
    }

    [Fact]
    public void AtEqualTotalsTheWiderSeekSetWins()
    {
        var b = ColRefSet.Singleton(new ColRefId(1));

        var seeks = Seeks(
            Candidate(b, seek: [0]) with { SeekCardinality = 500.0 },
            Candidate(b, seek: [0, 1]) with { SeekCardinality = 500.0 });

        Assert.Equal(2, seeks.Candidates[0]);
    }

    [Fact]
    public void AlignedCoveringOnlySkipsUnalignedAndPartialIndexes()
    {
        var all = ColRefSet.From([new ColRefId(1), new ColRefId(2)]);
        var part = ColRefSet.Singleton(new ColRefId(1));

        var seeks = Seeks(Candidate(all, seek: [0]), Candidate(part, seek: [1]), aligned: true);

        Assert.Equal(0, seeks.Count);
    }

    [Theory]
    [InlineData(1000.0, 5.0, false, 2, 0)]
    [InlineData(100.0, 500.0, true, 0, 1)]
    public void TheSingleIndexIsTheCheaperOfTheClusteredAndTheFirstChosen(
        double baseRows,
        double firstRows,
        bool offersBase,
        int chosen,
        int conjunct)
    {
        var input = Selection(baseRows, firstRows, [1]);

        var result = IndexStrategyPlanSelection.SingleIndex(0, false, input, null, out var selection)!;

        Assert.Equal(offersBase ? baseRows : firstRows, result.Rows);
        Assert.Equal(offersBase, selection!.OffersBase);
        Assert.Equal(chosen, selection.ChosenCount);
        Assert.Equal(new[] { conjunct }, result.Conjuncts);
    }

    [Theory]
    [InlineData(4, false)]
    [InlineData(0, true)]
    public void AFinishedOrBlockedStrategyHasNoSingleIndex(int state, bool blocked) =>
        Assert.Null(IndexStrategyPlanSelection.SingleIndex(state, blocked, Selection(1.0, 1.0, null), null, out _));

    [Fact]
    public void WithoutAChosenIndexOrClusteredSolutionThereIsNoSingleIndex()
    {
        var input = Selection(1.0, 500.0, null) with { Candidates = [null, null, null] };

        Assert.Null(IndexStrategyPlanSelection.SingleIndex(0, false, input, null, out var selection));
        Assert.Equal(0, selection!.ChosenCount);
    }

    private static IndexStrategyOptimalInput Optimal(params IndexStrategyCoveringCandidate?[] candidates)
    {
        var selection = Selection(1.0, 1.0, null) with { Candidates = candidates, ConjunctCount = 0 };
        return new IndexStrategyOptimalInput(selection, [], [false, false, false], 0, false, false, false, false);
    }

    private static IndexStrategyCoveringCandidate Strategy(long cost, double rows, bool covers = true, int[]? seek = null) =>
        Candidate(covers ? ColRefSet.From([new ColRefId(1), new ColRefId(2)]) : ColRefSet.Empty, seek: seek)
            with { Cost = cost, TableRows = rows };

    [Fact]
    public void AnIndexReturningOneRowIsOptimal()
    {
        var found = IndexStrategyPlanOptimal.Find(Optimal(Strategy(5, 100.0), Strategy(50, 1.0), Strategy(1, 100.0)))!;

        Assert.Equal([1], found.Chosen);
        Assert.True(found.IsOptimal);
    }

    [Fact]
    public void TheLastSingleRowIndexIsTakenEvenWhenItDoesNotCover()
    {
        var found = IndexStrategyPlanOptimal.Find(Optimal(null, Strategy(50, 1.0, covers: false), null))!;

        Assert.Equal([1], found.Chosen);
    }

    [Fact]
    public void TheCheapestCoveringIndexIsNotDominated()
    {
        var found = IndexStrategyPlanOptimal.Find(Optimal(Strategy(30, 100.0), Strategy(10, 100.0), Strategy(20, 100.0)))!;

        Assert.Equal([1], found.Chosen);
    }

    [Fact]
    public void ARivalSeekingOutsideTheCandidateSeekDominates()
    {
        var input = Optimal(Strategy(10, 100.0), Strategy(20, 100.0, seek: [0]), null);

        Assert.Null(IndexStrategyPlanOptimal.Find(input));
    }

    [Fact]
    public void AWorthwhileFilteredStrategyEndsTheSearch()
    {
        var input = Optimal(Strategy(10, 100.0), null, null) with { FilteredStrategyWorthwhile = _ => true };

        Assert.Null(IndexStrategyPlanOptimal.Find(input));
    }

    [Fact]
    public void ADisjunctionSkipsAScanningCandidate()
    {
        var input = Optimal(Strategy(10, 100.0), null, null);

        var found = IndexStrategyPlanOptimal.Find(input with
        {
            Selection = input.Selection with { ConjunctCount = 1 },
            DisjunctionConjuncts = [true],
        });

        Assert.Null(found);
    }
}
