using SilentScan.Core.Optimizer.Engine.Rules;
using SilentScan.Core.Optimizer.Ir;

namespace SilentScan.Tests.Unit;

public sealed class IndexStrategyMissingIndexTests
{
    private static ColRefId Id(int id) => new(id);

    private static ColRefSet Columns(params int[] ids) => ColRefSet.From(ids.Select(Id));

    private static IndexStrategyMissingIndexInput Input() =>
        new()
        {
            SargableColumns = Columns(1, 2),
            EqualityColumns = Columns(1),
            HasBaseIndex = true,
            IsHeap = true,
            BaseIndexPages = 100,
            TableCardinality = 8192,
            EqualityMatchingRows = 100,
            TableColumns = Columns(1, 2, 3, 4),
            ReferencedColumns = Columns(3),
            KeyLength = _ => 8,
            RowLength = _ => 100,
        };

    private static IndexStrategyExistingIndex Index(bool flag, int[] keys, params int[] covered) =>
        new(null, keys.Select(Id).ToList(), flag, Columns(covered));

    [Fact]
    public void SuggestsEqualityInequalityAndIncludedColumns()
    {
        var suggestion = IndexStrategyMissingIndex.Suggest(Input());

        Assert.NotNull(suggestion);
        Assert.Equal(Columns(1), suggestion.EqualityColumns);
        Assert.Equal(Columns(2), suggestion.InequalityColumns);
        Assert.Equal(Columns(1, 2, 3), suggestion.IncludedColumns);

        Assert.Equal(2, suggestion.Pages);
    }

    [Fact]
    public void WithoutEqualityColumnsPagesAreAThird()
    {
        var suggestion = IndexStrategyMissingIndex.Suggest(Input() with { EqualityColumns = ColRefSet.Empty });

        Assert.NotNull(suggestion);
        Assert.Equal(41, suggestion.Pages);
    }

    [Fact]
    public void FewMatchingRowsSkipIncludedColumns()
    {
        var suggestion = IndexStrategyMissingIndex.Suggest(Input() with { EqualityMatchingRows = 49 });

        Assert.NotNull(suggestion);
        Assert.True(suggestion.IncludedColumns.IsEmpty);
    }

    [Fact]
    public void Flag2OfD2KeepsSmallTablesAndOmitsIncludedColumns()
    {
        var suggestion = IndexStrategyMissingIndex.Suggest(Input() with { BaseIndexPages = 1, TableFlagsD2 = 2 });

        Assert.NotNull(suggestion);
        Assert.True(suggestion.IncludedColumns.IsEmpty);
    }

    [Fact]
    public void ExcludedColumnsLeaveTheIncludeList()
    {
        var suggestion = IndexStrategyMissingIndex.Suggest(
            Input() with { TableFlagsD0 = 4, ColumnsExcludedFromIncludes = Columns(3) });

        Assert.NotNull(suggestion);
        Assert.Equal(Columns(1, 2), suggestion.IncludedColumns);
    }

    [Fact]
    public void UniquifierLeavesTheTableColumnsOfANonUniqueRowstoreClusteredTable()
    {
        var input = Input() with { IsHeap = false, UniquifierColumn = Id(3) };

        Assert.Equal(Columns(1, 2), IndexStrategyMissingIndex.Suggest(input)!.IncludedColumns);
        Assert.Equal(Columns(1, 2, 3), IndexStrategyMissingIndex.Suggest(input with { BaseIndexFlag8 = true })!.IncludedColumns);
    }

    [Fact]
    public void EachGateStopsTheSuggestion()
    {
        var input = Input();
        IndexStrategyMissingIndexInput[] stopped =
        [
            input with { AlreadySuggested = true },
            input with { HasClusteredColumnstore = true },
            input with { SargableColumns = ColRefSet.Empty },
            input with { TableFlagsD4 = 0x20 },
            input with { TableFlagsD1 = 0x04 },
            input with { TableFlagsD1 = 0x80 },
            input with { TableFlagsD1 = 0x20 },
            input with { HasBaseIndex = false },
            input with { BaseIndexPages = 32 },
            input with { TableCardinality = 49 },
            input with { KeyLength = _ => 1701 },
            input with { IsNonDeterministicComputed = c => c.Value == 3 },
            input with { IsDisallowedKeyType = c => c.Value == 3 },
            input with { ReferencedColumns = Columns(0x8000008), TableColumns = Columns(1, 2, 0x8000008) },
            input with { SargableColumns = Columns(9), EqualityColumns = ColRefSet.Empty, TableColumns = Columns(1) },
            input with { SargableColumns = ColRefSet.From(Enumerable.Range(1, 33).Select(Id)) },
        ];

        Assert.All(stopped, item => Assert.Null(IndexStrategyMissingIndex.Suggest(item)));
        Assert.NotNull(IndexStrategyMissingIndex.Suggest(input with { HasClusteredColumnstore = true, ContextBit39 = true }));
        Assert.NotNull(IndexStrategyMissingIndex.Suggest(input with { TableFlagsD1 = 3 }));
        Assert.NotNull(IndexStrategyMissingIndex.Suggest(input with { KeyLength = _ => 1700 }));
    }

    [Theory]
    [InlineData(false, new[] { 1, 2 }, new[] { 1, 2, 3 }, false)]
    [InlineData(false, new[] { 1 }, new[] { 1, 2, 3 }, true)]
    [InlineData(false, new[] { 2, 1 }, new[] { 1, 2, 3 }, true)]
    [InlineData(false, new[] { 1, 2 }, new[] { 1, 2 }, true)]
    [InlineData(true, new[] { 1, 2 }, new[] { 1, 2, 3 }, true)]
    public void AnExistingIndexThatServesStopsTheSuggestion(bool flag, int[] keys, int[] covered, bool suggested)
    {
        var suggestion = IndexStrategyMissingIndex.Suggest(Input() with { Indexes = [Index(flag, keys, covered)] });

        Assert.Equal(suggested, suggestion is not null);
    }

    [Fact]
    public void CoverageIsIgnoredWhenFewRowsMatch()
    {
        var input = Input() with { EqualityMatchingRows = 1, Indexes = [Index(false, [1, 2])] };

        Assert.Null(IndexStrategyMissingIndex.Suggest(input));
        Assert.NotNull(IndexStrategyMissingIndex.Suggest(input with { AlwaysCheckCoverage = true }));
    }

    [Theory]
    [InlineData(49.0, 10, 0, false)]
    [InlineData(50.0, 1, 0, false)]
    [InlineData(50.0, 1, 2, true)]
    [InlineData(50.0, 2, 0, true)]
    public void AStrategyEntryCanEndTheSearch(double rows, long pages, int d2, bool suggested)
    {
        var index = Index(false, [4]) with { Strategy = new IndexStrategyCoveringIndexState(rows, pages, null) };

        var suggestion = IndexStrategyMissingIndex.Suggest(Input() with { Indexes = [index], TableFlagsD2 = (byte)d2 });

        Assert.Equal(suggested, suggestion is not null);
    }

    [Fact]
    public void ConsumedPredicatesAreLeftOutOfTheKeyTest()
    {
        var index = Index(false, [1], 1) with
        {
            Strategy = new IndexStrategyCoveringIndexState(100, 10, new HashSet<int> { 1 }),
        };
        var input = Input() with
        {
            Indexes = [index],
            Predicates =
            [
                new IndexStrategyMissingIndexPredicate(2, Id(1), Columns(1)),
                new IndexStrategyMissingIndexPredicate(3, Id(2), Columns(2)),
            ],
        };

        Assert.Null(IndexStrategyMissingIndex.Suggest(input));

        var kind8 = input with
        {
            Predicates = [new IndexStrategyMissingIndexPredicate(8, Id(2), Columns(2))],
            Indexes = [index with { Strategy = new IndexStrategyCoveringIndexState(100, 10, new HashSet<int>()) }],
        };

        Assert.NotNull(IndexStrategyMissingIndex.Suggest(kind8));
    }
}
