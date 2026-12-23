using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Engine.Cardinality;

namespace SilentScan.Tests.Unit;

public sealed class CaseHistogramLegacyUnionUnitTests
{
    private static LegacyHistogramWalk Column()
    {
        var statistic = new CatalogStatisticsInfo(
            "s",
            false,
            false,
            HistogramStepsRaw:
            [
                new CatalogHistogramStep(0, "0", 0.0, 10.0, 0.0, 1.0),
                new CatalogHistogramStep(10, "10", 90.0, 10.0, 9.0, 10.0),
            ]);
        return LegacyHistogramWalk.Load(statistic, 110.0)!.Value.Histogram;
    }

    [Fact]
    public void ValueInsideARangeOfOneBranchTakesOnlyTheEqualRowsOfTheOther()
    {
        var union = Column().Normalized(55.0).Union(LegacyHistogramWalk.Constant(5, 100.0, null)!);

        Assert.Equal(155.0, union.TotalRows, 9);
        Assert.Equal(100.0, union.Equal(5).KeyedRows, 9);
        Assert.Equal(5.0, union.Equal(10).KeyedRows, 9);
        Assert.Equal(10.0, union.Equal(3).KeyedRows, 9);
    }

    [Fact]
    public void AddingAConstantToABranchMovesItsBoundaries()
    {
        var shifted = Column().Shifted(1)!;

        Assert.Equal(10.0, shifted.Equal(1).KeyedRows, 9);
        Assert.Equal(10.0, shifted.Equal(11).KeyedRows, 9);
        Assert.Equal(0.0, shifted.Equal(0).KeyedRows, 9);
    }

    [Fact]
    public void NullBranchAddsRowsWithoutAValue()
    {
        var union = LegacyHistogramWalk.NullConstant(25.0).Union(Column());

        Assert.Equal(25.0, union.NullRows, 9);
        Assert.Equal(135.0, union.TotalRows, 9);
    }
}
