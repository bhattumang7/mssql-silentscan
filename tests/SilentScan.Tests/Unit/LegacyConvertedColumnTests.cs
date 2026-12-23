using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class LegacyConvertedColumnTests
{
    [Theory]
    [InlineData(SqlTypeCategory.Int, SqlTypeCategory.Decimal, true)]
    [InlineData(SqlTypeCategory.Decimal, SqlTypeCategory.Float, true)]
    [InlineData(SqlTypeCategory.Float, SqlTypeCategory.Int, true)]
    [InlineData(SqlTypeCategory.Char, SqlTypeCategory.VarChar, true)]
    [InlineData(SqlTypeCategory.VarChar, SqlTypeCategory.NVarChar, false)]
    [InlineData(SqlTypeCategory.VarChar, SqlTypeCategory.Int, false)]
    [InlineData(SqlTypeCategory.Int, SqlTypeCategory.VarChar, false)]
    public void HistogramIsKeptOnlyByOrderPreservingConversions(SqlTypeCategory source, SqlTypeCategory target, bool expected) =>
        Assert.Equal(expected, LegacyConvertedColumn.KeepsHistogram(new SqlType(source), new SqlType(target)));

    [Fact]
    public void FloatKeysThatRoundTogetherAreMerged()
    {
        var statistic = new CatalogStatisticsInfo(
            "ST", false, false, ["f"],
            HistogramStepsRaw:
            [
                new CatalogHistogramStep(1.0, "1", 0.0, 10.0, 0.0, 1.0),
                new CatalogHistogramStep(1.4, "1.4", 2.0, 3.0, 2.0, 1.0),
                new CatalogHistogramStep(2.6, "2.6", 1.0, 4.0, 1.0, 1.0),
            ]);

        var converted = LegacyConvertedColumn.Converted(
            statistic, new SqlType(SqlTypeCategory.Float), new SqlType(SqlTypeCategory.Decimal, Precision: 10, Scale: 0));

        Assert.Equal(2, converted.HistogramSteps.Count);
        Assert.Equal(15.0, converted.HistogramSteps[0].EqualRows);
        Assert.Equal(3.0, converted.HistogramSteps[1].RangeHighKey);
        Assert.Equal(1.0, converted.HistogramSteps[1].RangeRows);
        Assert.Equal(4.0, converted.HistogramSteps[1].EqualRows);
    }
}
