using SilentScan.Core.Catalog;

namespace SilentScan.Tests.Unit;

public sealed class CatalogStatisticsScalerTests
{
    [Fact]
    public void ScaleCatalog_ScalesCountsPagesAndHistogramWithoutMutatingOriginal()
    {
        var originalStat = new CatalogStatisticsInfo(
            Name: "IX_Orders_CustDate",
            NoRecompute: false,
            IsAutoCreated: false,
            KeyColumnsRaw: ["CustomerId", "OrderDate"],
            Properties: new CatalogStatisticsProperties(
                Rows: 1000,
                RowsSampled: 1000,
                Steps: 2,
                UnfilteredRows: 1000,
                ModificationCounter: 5),
            HistogramStepsRaw:
            [
                new CatalogHistogramStep(10, "10", 0.0, 200.0, 0.0, 0.0),
                new CatalogHistogramStep(50, "50", 600.0, 200.0, 20.0, 30.0),
            ],
            DensityVectorRaw:
            [
                new CatalogDensityVectorEntry(["CustomerId"], 0.05, 4.0),
                new CatalogDensityVectorEntry(["CustomerId", "OrderDate"], 0.002, 8.0),
            ]);

        var originalTable = new CatalogTable(
            SchemaName: "dbo",
            Name: "Orders",
            Kind: CatalogTableKind.Table,
            Columns: [],
            Indexes:
            [
                new CatalogIndex("PK_Orders", CatalogIndexKind.PrimaryKey, true, ["OrderId"], [], IsClustered: true, PageCount: 50),
                new CatalogIndex("IX_Orders_CustDate", CatalogIndexKind.Index, false, ["CustomerId", "OrderDate"], [], PageCount: 20),
            ],
            SourcePath: "dbo.Orders",
            SourceLine: 0,
            Statistics: [originalStat],
            RowCount: 1000,
            DataPageCount: 48);

        var catalog = new DatabaseCatalog();
        catalog.AddOrReplace(originalTable);

        var scaledCatalog = CatalogStatisticsScaler.ScaleCatalog(catalog, 10.0, scaleDistinctValues: false);
        var scaledTable = scaledCatalog.Find("dbo.Orders")!;
        var scaledStat = Assert.Single(scaledTable.EffectiveStatistics);

        Assert.Equal(10000L, scaledTable.RowCount);
        Assert.Equal(480L, scaledTable.DataPageCount);
        Assert.Equal(500L, scaledTable.Indexes[0].PageCount);
        Assert.Equal(200L, scaledTable.Indexes[1].PageCount);
        Assert.Equal(10000L, scaledStat.Properties!.Rows);
        Assert.Equal(10000L, scaledStat.Properties.RowsSampled);
        Assert.Equal(2, scaledStat.Properties.Steps);
        Assert.Equal(50L, scaledStat.Properties.ModificationCounter);
        Assert.Equal(2000.0, scaledStat.HistogramSteps[0].EqualRows, 6);
        Assert.Equal(6000.0, scaledStat.HistogramSteps[1].RangeRows, 6);
        Assert.Equal(20.0, scaledStat.HistogramSteps[1].DistinctRangeRows, 6);
        Assert.Equal(300.0, scaledStat.HistogramSteps[1].AverageRangeRows, 6);
        Assert.Equal(0.05, scaledStat.DensityVector[0].AllDensity, 6);

        Assert.Equal(1000L, catalog.Find("dbo.Orders")!.RowCount);
        Assert.Equal(600.0, originalStat.HistogramSteps[1].RangeRows, 6);
    }

    [Fact]
    public void ScaleTable_WithScaleDistinctValues_ScalesDistinctAndDensity()
    {
        var stat = new CatalogStatisticsInfo(
            Name: "IX_Items_Key",
            NoRecompute: false,
            IsAutoCreated: false,
            KeyColumnsRaw: ["KeyCol"],
            HistogramStepsRaw:
            [
                new CatalogHistogramStep(100, "100", 800.0, 200.0, 40.0, 20.0),
            ],
            DensityVectorRaw:
            [
                new CatalogDensityVectorEntry(["KeyCol"], 0.02, 4.0),
            ]);

        var table = new CatalogTable(
            SchemaName: "dbo",
            Name: "Items",
            Kind: CatalogTableKind.Table,
            Columns: [],
            Indexes: [],
            SourcePath: "dbo.Items",
            SourceLine: 0,
            Statistics: [stat],
            RowCount: 1000,
            DataPageCount: 10);

        var scaled = CatalogStatisticsScaler.ScaleTable(table, 100.0, scaleDistinctValues: true);
        var scaledStat = Assert.Single(scaled.EffectiveStatistics);

        Assert.Equal(100000L, scaled.RowCount);
        Assert.Equal(80000.0, scaledStat.HistogramSteps[0].RangeRows, 6);
        Assert.Equal(4000.0, scaledStat.HistogramSteps[0].DistinctRangeRows, 6);
        Assert.Equal(20.0, scaledStat.HistogramSteps[0].AverageRangeRows, 6);
        Assert.Equal(0.0002, scaledStat.DensityVector[0].AllDensity, 8);
    }
}
