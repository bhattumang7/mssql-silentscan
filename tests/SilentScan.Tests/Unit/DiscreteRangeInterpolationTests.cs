using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class DiscreteRangeInterpolationTests
{
    private const double TableRows = 21.0;

    private static CatalogStatisticsInfo Statistics() => new(
        "ST_D",
        false,
        false,
        ["D"],
        HistogramStepsRaw:
        [
            new CatalogHistogramStep(0m, "0", 0.0, 1.0, 0.0, 1.0),
            new CatalogHistogramStep(10m, "10", 18.0, 2.0, 9.0, 2.0),
        ]);

    [Theory]
    [InlineData(0, 6.0)]
    [InlineData(2, 6.8)]
    public void ScaleDecidesWhetherADecimalRangeIsDiscrete(int scale, double expected)
    {
        var rows = EngineHistogramCalculator.EvaluateInterval(
            Statistics(),
            3m,
            true,
            5m,
            true,
            TableRows,
            CardinalityModelOptions.New(170),
            new SqlType(SqlTypeCategory.Decimal, Precision: 9, Scale: scale)) * TableRows;

        Assert.Equal(expected, rows, 9);
    }
}
