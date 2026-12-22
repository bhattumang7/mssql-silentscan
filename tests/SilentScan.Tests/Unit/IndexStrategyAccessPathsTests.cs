using SilentScan.Core.Optimizer.Engine.Rules;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class IndexStrategyAccessPathsTests
{
    private static ColRefId Id(int id) => new(id);

    private static ColRefSet Columns(params int[] ids) => ColRefSet.From(ids.Select(Id));

    private static IndexStrategyIndexFacts Index(int id, byte typeBits = 0, params int[] covered) =>
        new(id) { TypeBits = typeBits, CoveredColumns = Columns(covered) };

    private static IndexStrategyIndexBuildResult Built(byte flags = 5, long cost = 10, params int[] provides) =>
        new(new IndexStrategyCoveringCandidate(flags, cost, Columns(provides)));

    private static IndexStrategyAccessPathInput Input(
        IReadOnlyList<IndexStrategyIndexFacts> indexes,
        IReadOnlyList<int>? forced = null,
        IndexStrategyContext? context = null,
        Func<IndexStrategyIndexBuildRequest, IndexStrategyIndexBuildResult>? build = null) =>
        new(
            context ?? new IndexStrategyContext(),
            new IndexStrategyTableFacts { Indexes = indexes },
            new IndexStrategyGetExpression { ForcedIndexIds = forced },
            new IndexStrategyRequirements(),
            build ?? (_ => Built()))
        {
            ReferencedColumns = Columns(1),
        };

    private static bool Kept(IndexStrategyAccessPathInput input) =>
        IndexStrategyAccessPaths.Build(input).Candidates[0] is not null;

    [Theory]
    [InlineData(1215999, false)]
    [InlineData(1216000, true)]
    [InlineData(1216248, true)]
    [InlineData(1216249, false)]
    public void JsonIndexHintsAreInAFixedIdRange(int id, bool expected) =>
        Assert.Equal(expected, IndexStrategyAccessPaths.ForcesJsonIndex([1, id]));

    [Theory]
    [InlineData(new int[0], 0, false, true)]
    [InlineData(new[] { 0 }, 0, false, false)]
    [InlineData(new[] { 0 }, 8, false, true)]
    [InlineData(new[] { 2 }, 0, false, true)]
    [InlineData(new[] { 0 }, 0, true, true)]
    [InlineData(null, 8, false, false)]
    public void ForcedPathDependsOnTheHintList(int[]? ids, int flagsB3, bool planHint, bool expected) =>
        Assert.Equal(expected, IndexStrategyAccessPaths.UsesForcedPath(ids, (byte)flagsB3, planHint));

    [Theory]
    [InlineData(130, 0, true)]
    [InlineData(129, 0, false)]
    [InlineData(150, 4, false)]
    public void MemoryOptimizedHeapNeedsCompatibility130(int level, int flags, bool expected) =>
        Assert.Equal(expected, IndexStrategyAccessPaths.PermitsMemoryOptimizedHeap(level, (byte)flags));

    [Fact]
    public void SamplingLooksAtTheLeadingKeyColumn()
    {
        var index = Index(2) with { KeyColumns = [Id(1), Id(2)] };
        var excluded = Columns(1);

        Assert.False(IndexStrategyAccessPaths.ConsidersIndexForSampling(index, excluded));
        Assert.True(IndexStrategyAccessPaths.ConsidersIndexForSampling(index with { IsPartitioned = true }, excluded));
        Assert.True(IndexStrategyAccessPaths.ConsidersIndexForSampling(Index(2), excluded));
        Assert.True(IndexStrategyAccessPaths.ConsidersIndexForSampling(
            index with { KeyColumns = [Id(1)], HasPartitionIdColumn = true },
            excluded));
        Assert.Throws<InvalidOperationException>(() => IndexStrategyAccessPaths.ConsidersIndexForSampling(
            index with { KeyColumns = [Id(1)], IsPartitioned = true },
            excluded));
    }

    [Fact]
    public void ForcedIndexesAreRecordedInHintOrder()
    {
        var requests = new List<IndexStrategyIndexBuildRequest>();
        var input = Input(
            [Index(1), Index(2), Index(3)],
            [3, 1],
            build: request =>
            {
                requests.Add(request);
                return Built();
            });

        var result = IndexStrategyAccessPaths.Build(input with { Flag253 = true });

        Assert.True(result.Forced);
        Assert.False(result.Stopped);
        Assert.False(result.Flag253);
        Assert.Equal([2, 0], result.RecordedPositions);
        Assert.Null(result.Candidates[1]);
        Assert.All(requests, request => Assert.True(request.Forced));
    }

    [Fact]
    public void ForcedPathStopsForEachRefusal()
    {
        var one = Input([Index(1)], [1]);
        IndexStrategyAccessPathInput[] stopped =
        [
            Input([Index(1)], []),
            Input([Index(1), Index(2)], [1, 2], new IndexStrategyContext { Flags69 = 8 }),
            Input([Index(1), Index(2)], [1, 2], new IndexStrategyContext { Flags48 = 1 }),
            Input([Index(1), Index(2)], [1, 2], new IndexStrategyContext { Flags68 = 0x20, OptionBit = bit => bit == 180 }),
            one with { ColumnstoreBaseRule = true },
            one with { BuildIndex = _ => Built() with { StopsStrategy = true } },
            one with { BuildIndex = _ => new IndexStrategyIndexBuildResult((IndexStrategyCoveringCandidate?)null) },
            one with { HasSeekSpecification = true, BuildIndex = _ => Built(1) },
            Input([Index(1) with { StorageAnswersVirtual18 = false }], [1]) with { SamplesTable = true },
            Input([Index(1) with { HasPropertyAt370 = true }], [1]) with { HasExpressionColumn = true },
            Input([Index(1, 2)], [1], new IndexStrategyContext { IgnoreNonclusteredColumnstore = (_, _) => true }),
        ];

        Assert.All(stopped, input => Assert.True(IndexStrategyAccessPaths.Build(input).Stopped));
        Assert.False(IndexStrategyAccessPaths.Build(one).Stopped);
    }

    [Fact]
    public void AForcedIdThatIsNotAnIndexRaises() =>
        Assert.Throws<InvalidOperationException>(() => IndexStrategyAccessPaths.Build(Input([Index(1)], [7])));

    [Fact]
    public void APlanHintIntersectionSuppliesIdsAndMarks()
    {
        var requests = new List<IndexStrategyIndexBuildRequest>();
        var input = Input(
            [Index(1), Index(2)],
            context: new IndexStrategyContext { FlagsB6 = 2, FeatureSwitch = number => number == 0x8a },
            build: request =>
            {
                requests.Add(request);
                return Built();
            });

        IndexStrategyAccessPaths.Build(input with
        {
            PlanHintIntersection = new IndexStrategyPlanHintMatch([2, 1], [true]),
        });

        Assert.Equal([false, true], requests.Select(request => request.UnmatchedByPlanHint));
        Assert.Equal([1, 0], requests.Select(request => request.Position));
    }

    [Fact]
    public void UnforcedSkipsNeedTheirOwnFacts()
    {
        var online = Index(1) with { State = 2, TypeBits = 4, Stage2OfBuildingOnline = true };
        var memory = Input([Index(1, 2)]) with
        {
            Table = new IndexStrategyTableFacts { FlagsD2 = 2, Indexes = [Index(1, 2)] },
            Context = new IndexStrategyContext { Flags48 = 1 },
        };
        IndexStrategyAccessPathInput[] skipped =
        [
            Input([online]),
            Input([online with { Stage2OfBuildingOnline = false }], context: new IndexStrategyContext { Flags6A = 0x10 }),
            memory,
            Input([Index(1) with { HasPropertyAt370 = true }]) with { HasExpressionColumn = true },
            Input(
                [Index(1) with { SecondTypeBits = 8 }],
                context: new IndexStrategyContext { OptionBit = bit => bit == 40 }),
            Input([Index(1)]) with { ColumnstoreBaseRule = true },
            Input([Index(1, 2)], context: new IndexStrategyContext { IgnoreNonclusteredColumnstore = (_, _) => true }),
            Input([Index(1) with { PartitionsAlignedWithBase = false }], context: new IndexStrategyContext { SamplingRequiresAlignedPartitions = true })
                with { SamplesTable = true },
        ];

        Assert.All(skipped, input => Assert.False(Kept(input)));
        Assert.True(Kept(Input([online], context: new IndexStrategyContext { Flags6A = 0x10 })));
        Assert.True(Kept(Input([Index(1, 0, 1)]) with { ColumnstoreBaseRule = true }));
    }

    [Theory]
    [InlineData(new[] { 1, 2 }, 2, false)]
    [InlineData(new[] { 2, 1 }, 2, true)]
    [InlineData(new[] { 1 }, 2, true)]
    [InlineData(new[] { 1, 2 }, 3, true)]
    public void RepartitioningIndexesMustMatchTheRepartitionColumns(int[] scheme, int functionColumns, bool skipped)
    {
        var index = Index(2) with
        {
            IsRepartitioningIndex = true,
            Repartition = new IndexStrategyRepartitionState(scheme, functionColumns, [1, 2]),
        };
        var input = Input([index]) with
        {
            Table = new IndexStrategyTableFacts { Repartitioning = true, Indexes = [index] },
        };

        Assert.Equal(skipped, !Kept(input));
    }

    [Theory]
    [InlineData(150, false)]
    [InlineData(120, true)]
    public void SamplingPrunesByCoverageFromCompatibility130(int level, bool nonCoveringKept)
    {
        var keys = new[] { Index(1) with { KeyColumns = [Id(5)] }, Index(2) with { KeyColumns = [Id(5)] }, Index(3) };
        var input = Input(
            keys,
            context: new IndexStrategyContext { CompatibilityLevel = level },
            build: request => Built(5, 10, request.Position == 1 ? [2] : [1])) with
        {
            SamplesTable = true,
        };

        var candidates = IndexStrategyAccessPaths.Build(input).Candidates;

        Assert.NotNull(candidates[0]);
        Assert.Equal(nonCoveringKept, candidates[1] is not null);
        Assert.NotNull(candidates[2]);
    }

    [Theory]
    [InlineData(150, true, false)]
    [InlineData(120, false, true)]
    public void SamplingKeepsUnconsideredCoveringIndexesFromCompatibility130(int level, bool covering, bool other)
    {
        var input = Input(
            [Index(1) with { KeyColumns = [Id(5)] }, Index(2) with { KeyColumns = [Id(6)] }],
            context: new IndexStrategyContext { CompatibilityLevel = level, SamplingExcludedColumns = Columns(5) },
            build: request => Built(5, 10, request.Position == 0 ? [1] : [2])) with
        {
            SamplesTable = true,
        };

        var candidates = IndexStrategyAccessPaths.Build(input).Candidates;

        Assert.Equal(covering, candidates[0] is not null);
        Assert.Equal(other, candidates[1] is not null);
    }

    [Fact]
    public void UnforcedSizeLimitDropsToOne()
    {
        var input = Input([Index(1)]);

        Assert.Equal(0x14, IndexStrategyAccessPaths.Build(input).IndexSetSizeLimit);
        Assert.Equal(1, IndexStrategyAccessPaths.Build(input with { HasSeekSpecification = true }).IndexSetSizeLimit);
        Assert.Equal(1, IndexStrategyAccessPaths.Build(input with { CoveringAlignedOnly = true }).IndexSetSizeLimit);
        Assert.Equal(
            1,
            IndexStrategyAccessPaths.Build(input with { Context = new IndexStrategyContext { TraceFlag = flag => flag == 9115 } })
                .IndexSetSizeLimit);
    }

    [Fact]
    public void TheFilteredStrategyStaysOnlyWhenForcedOrSmaller()
    {
        var strategy = new IndexStrategyFilteredStrategy(Index(1) with { Pages = 10 });
        IndexStrategyCoveringCandidate?[] larger = [null, new(5, 11, ColRefSet.Empty)];
        IndexStrategyCoveringCandidate?[] equal = [new(5, 10, ColRefSet.Empty)];

        Assert.NotNull(IndexStrategyAccessPaths.KeepFilteredStrategy(strategy, larger, false));
        Assert.Null(IndexStrategyAccessPaths.KeepFilteredStrategy(strategy, equal, false));
        Assert.True(IndexStrategyAccessPaths.KeepFilteredStrategy(strategy, larger, true)!.Forced);
        Assert.NotNull(IndexStrategyAccessPaths.KeepFilteredStrategy(strategy with { Forced = true }, equal, false));
        Assert.Null(IndexStrategyAccessPaths.KeepFilteredStrategy(null, larger, true));

        var columnstore = strategy with
        {
            Index = Index(1, 2) with
            {
                HasDeltaStore = true,
                SegmentPages = 3,
                DeltaStorePagesAt48 = 3,
                DeltaStorePagesAt28 = 3,
            },
        };
        Assert.NotNull(IndexStrategyAccessPaths.KeepFilteredStrategy(columnstore, equal, false));
    }
}
