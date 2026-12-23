using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class HistogramIntervalFilterKeyTypeTests
{
    private static CatalogStatisticsInfo Statistics(object low, object high) => new(
        "s",
        false,
        false,
        ["c"],
        HistogramStepsRaw:
        [
            new CatalogHistogramStep(low, null, 0.0, 10.0, 0.0, 1.0),
            new CatalogHistogramStep(high, null, 90.0, 10.0, 9.0, 10.0),
        ]);

    private static double Fraction(object low, object high, SqlType type, object bound)
    {
        var histogram = WalkHistogram.Build(Statistics(low, high), type);
        Assert.NotNull(histogram);
        Assert.True(EngineHistogramIntervalFilter.TryFilter(
            histogram, [new IntervalElement(bound, EngineHistogramIntervalFilter.GreaterThan)], false, 170, out var filtered));
        Assert.NotNull(filtered);
        return filtered.TotalRows / histogram.TotalRows;
    }

    [Fact]
    public void TryFilter_DateTimeKeys_RestrictsTheHistogram() =>
        Assert.InRange(
            Fraction(new DateTime(2020, 1, 1), new DateTime(2020, 1, 11), new SqlType(SqlTypeCategory.DateTime), new DateTime(2020, 1, 6)),
            0.4,
            0.7);

    [Fact]
    public void TryFilter_DateKeys_RestrictsTheHistogramByDays() =>
        Assert.InRange(
            Fraction(new DateTime(2020, 1, 1), new DateTime(2020, 1, 11), new SqlType(SqlTypeCategory.Date), new DateTime(2020, 1, 6)),
            0.3,
            0.7);

    [Fact]
    public void TryFilter_WholeDecimalKeys_RestrictsTheHistogram() =>
        Assert.InRange(
            Fraction(0m, 10m, new SqlType(SqlTypeCategory.Decimal, Precision: 9, Scale: 0), 5m),
            0.3,
            0.7);

    [Fact]
    public void TryFilter_FloatKeys_RestrictsTheHistogram() =>
        Assert.InRange(Fraction(0.0, 10.0, new SqlType(SqlTypeCategory.Float), 5m), 0.4, 0.7);

    [Fact]
    public void TryFilter_DateTimeElementOnNumberKeys_Declines()
    {
        var histogram = WalkHistogram.Build(Statistics(0.0, 10.0), new SqlType(SqlTypeCategory.Float));
        Assert.NotNull(histogram);
        Assert.False(EngineHistogramIntervalFilter.TryFilter(
            histogram, [new IntervalElement(new DateTime(2020, 1, 1), EngineHistogramIntervalFilter.GreaterThan)], false, 170, out _));
    }
}
