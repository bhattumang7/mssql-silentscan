using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine.Cardinality;

namespace SilentScan.Tests.Unit;

public sealed class SampledStatisticsOutOfBoundsTests
{
    private const double TableRows = 200_000.0;
    private const double HistogramDistinct = 17_780.0;

    private static CatalogStatisticsInfo Statistics(long? rowsSampled, string? filter = null) => new(
        "ST_K",
        false,
        false,
        ["K"],
        FilterDefinition: filter,
        Properties: new CatalogStatisticsProperties(200_000, rowsSampled, 2, 200_000, 0),
        HistogramStepsRaw:
        [
            new CatalogHistogramStep(0, "0", 0.0, 10.0, 0.0, 1.0),
            new CatalogHistogramStep(20_000, "20000", 199_980.0, 10.0, 17_778.0, 199_980.0 / 17_778.0),
        ]);

    private static double Equality(CatalogStatisticsInfo statistics, int value, CardinalityModelOptions options) =>
        HistogramEvaluator.EvaluateEquality(statistics, value, TableRows, options) * TableRows;

    [Theory]
    [InlineData(120, false, 200_000.0)]
    [InlineData(160, false, 200_000.0)]
    [InlineData(170, false, 160_613.0)]
    [InlineData(120, true, 160_613.0)]
    public void ValueOutsideASampledHistogramTakesTheAverageFrequency(int level, bool hotfixes, double numerator)
    {
        var options = CardinalityModelOptions.New(level) with { QueryOptimizerHotfixesEnabled = hotfixes };
        var statistics = Statistics(39_387);

        Assert.Equal(numerator / HistogramDistinct, Equality(statistics, 9_000_000, options), 6);
        Assert.Equal(numerator / HistogramDistinct, Equality(statistics, -5, options), 6);
        Assert.Equal(
            numerator / HistogramDistinct,
            HistogramEvaluator.EvaluateInterval(statistics, 9_000_000, false, null, false, TableRows, options) * TableRows,
            6);
    }

    [Fact]
    public void FullScanStatisticsWithoutModificationsEstimateNothing()
    {
        Assert.Equal(0.0, Equality(Statistics(200_000), 9_000_000, CardinalityModelOptions.New(160)));
    }

    [Fact]
    public void LegacyEstimatorAndDisabledLogicEstimateNothing()
    {
        Assert.Equal(0.0, Equality(Statistics(39_387), 9_000_000, CardinalityModelOptions.Legacy()));
        Assert.Equal(0.0, Equality(Statistics(39_387), 9_000_000, CardinalityModelOptions.New(160) with { DisableAscendingKeyLogic = true }));
    }

    [Fact]
    public void UnknownRowsSampledIsNotGuessed()
    {
        Assert.Throws<UnmodeledEstimateException>(() => Equality(Statistics(null), 9_000_000, CardinalityModelOptions.New(160)));
    }

    [Fact]
    public void FilteredStatisticsOutsideTheHistogramAreNotModelled()
    {
        Assert.Throws<UnmodeledEstimateException>(
            () => Equality(Statistics(39_387, "([K]>(-10))"), 9_000_000, CardinalityModelOptions.New(160)));
    }

    [Theory]
    [InlineData(130, false, 130)]
    [InlineData(130, true, 170)]
    [InlineData(180, true, 180)]
    public void HotfixesOpenTheIntervalTranslationGates(int level, bool hotfixes, int expected)
    {
        var options = CardinalityModelOptions.New(level) with { QueryOptimizerHotfixesEnabled = hotfixes };

        Assert.Equal(expected, options.IntervalTranslationLevel);
    }
}
