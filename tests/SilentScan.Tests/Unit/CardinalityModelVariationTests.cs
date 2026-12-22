using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;

namespace SilentScan.Tests.Unit;

public sealed class CardinalityModelVariationTests
{
    private static CardinalityModelOptions Options(int compatibilityLevel, params int[] traceFlags) =>
        CardinalityModelOptions.From(new DatabaseCatalog
        {
            CompatibilityLevel = compatibilityLevel,
            EnabledGlobalTraceFlags = new HashSet<int>(traceFlags),
        });

    [Fact]
    public void CorrelatedDistinctValues_AreNotImpliedByCompatibilityLevelAndHotfixes()
    {
        var catalog = new DatabaseCatalog { CompatibilityLevel = 160, QueryOptimizerHotfixesEnabled = true };

        Assert.False(CardinalityModelOptions.From(catalog).AssumeCorrelatedDistinctValues);
        Assert.False(Options(160, 4199).AssumeCorrelatedDistinctValues);
        Assert.True(Options(160, 10074).AssumeCorrelatedDistinctValues);
    }

    [Theory]
    [InlineData(9474, true)]
    [InlineData(9478, true)]
    [InlineData(9480, true)]
    [InlineData(9479, false)]
    [InlineData(9477, false)]
    public void FineHistogramAlignment_FollowsTheWalkerClassBit(int traceFlag, bool expected)
    {
        Assert.Equal(expected, Options(160, traceFlag).UseFineHistogramJoinAlignment);
    }

    [Theory]
    [InlineData(160, new int[0], 100.0)]
    [InlineData(160, new[] { 9488 }, 1.0)]
    [InlineData(160, new[] { 2384 }, 3.0)]
    [InlineData(160, new[] { 2384, 9488 }, 3.0)]
    [InlineData(160, new[] { 2385 }, 100.0)]
    [InlineData(160, new[] { 2386, 2384 }, 10000.0)]
    [InlineData(110, new int[0], 1.0)]
    [InlineData(110, new[] { 9488 }, 1.0)]
    [InlineData(110, new[] { 2384 }, 3.0)]
    [InlineData(110, new[] { 2385, 2384 }, 100.0)]
    [InlineData(110, new[] { 2386, 2385 }, 10000.0)]
    public void MultiStatementFunctionRowGuess_FollowsTheTraceFlagOrder(int compatibilityLevel, int[] traceFlags, double expected)
    {
        var table = new CatalogTable(
            "dbo", "F", CatalogTableKind.Table,
            [new CatalogColumn("A", null, false, false, false, false)],
            [],
            "dbo.F", 0, RowCount: 500);

        var rows = GroupByAndTopCardinalityEstimator.EstimateTableSource(table, TableValuedFunctionKind.MultiStatement, Options(compatibilityLevel, traceFlags));

        Assert.Equal(expected, rows);
    }
}
