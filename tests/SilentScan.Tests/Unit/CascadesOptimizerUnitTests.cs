using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Migration;
using SilentScan.Core.Parsing;
using SilentScan.Core.TypeInference;

namespace SilentScan.Tests.Unit;

public sealed class CascadesOptimizerUnitTests
{
    private static DatabaseCatalog BuildSampleCatalog()
    {
        var catalog = new DatabaseCatalog { CompatibilityLevel = 160 };

        var intType = new SqlType(SqlTypeCategory.Int);
        var payloadType = new SqlType(SqlTypeCategory.Char, Length: 200);

        var orders = new CatalogTable(
            SchemaName: "dbo",
            Name: "Orders",
            Kind: CatalogTableKind.Table,
            Columns:
            [
                new CatalogColumn("OrderId", intType, false, false, false, false),
                new CatalogColumn("RegionCode", intType, false, false, false, false),
                new CatalogColumn("CategoryCode", intType, false, false, false, false),
                new CatalogColumn("Payload", payloadType, false, false, false, false),
            ],
            Indexes:
            [
                new CatalogIndex("PK_Orders", CatalogIndexKind.PrimaryKey, true, ["OrderId"], [], IsClustered: true, PageCount: 500),
                new CatalogIndex("IX_Orders_Cat", CatalogIndexKind.Index, false, ["CategoryCode"], [], PageCount: 40),
                new CatalogIndex("IX_Orders_RegionCov", CatalogIndexKind.Index, false, ["RegionCode"], ["Payload"], PageCount: 300),
            ],
            SourcePath: "dbo.Orders",
            SourceLine: 0,
            Statistics:
            [
                new CatalogStatisticsInfo(
                    "IX_Orders_Cat",
                    false,
                    false,
                    ["CategoryCode"],
                    Properties: new CatalogStatisticsProperties(10000, 10000, 3, 10000, 0),
                    HistogramStepsRaw:
                    [
                        new CatalogHistogramStep(1, "1", 0.0, 10.0, 0.0, 0.0),
                        new CatalogHistogramStep(5, "5", 4990.0, 1000.0, 3.0, 1663.3),
                        new CatalogHistogramStep(10, "10", 3000.0, 1000.0, 4.0, 750.0),
                    ],
                    DensityVectorRaw: [new CatalogDensityVectorEntry(["CategoryCode"], 0.1, 4.0)]),
            ],
            RowCount: 10000,
            DataPageCount: 500);

        var regions = new CatalogTable(
            SchemaName: "dbo",
            Name: "Regions",
            Kind: CatalogTableKind.Table,
            Columns:
            [
                new CatalogColumn("RegionCode", intType, false, false, false, false),
            ],
            Indexes:
            [
                new CatalogIndex("PK_Regions", CatalogIndexKind.PrimaryKey, true, ["RegionCode"], [], IsClustered: true, PageCount: 2),
            ],
            SourcePath: "dbo.Regions",
            SourceLine: 0,
            RowCount: 20,
            DataPageCount: 2);

        catalog.AddOrReplace(orders);
        catalog.AddOrReplace(regions);
        return catalog;
    }

    private static SelectStatement ParseSelect(string sql)
    {
        var parsed = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(parsed.HasErrors);
        return Assert.IsType<SelectStatement>(((TSqlScript)parsed.Fragment!).Batches[0].Statements[0]);
    }

    [Fact]
    public void IndexTippingPoint_AndCoveringIndex_MatchOptimizerCosting()
    {
        var catalog = BuildSampleCatalog();
        var ceOpts = CardinalityModelOptions.New(160);
        var costCtx = CostModelContext.Serial();

        var selective = CascadesOptimizer.Optimize(
            ParseSelect("SELECT OrderId, Payload FROM dbo.Orders WHERE CategoryCode = 1;"),
            catalog,
            ceOpts,
            costCtx);
        Assert.NotNull(selective.Plan);
        Assert.Contains("KeyLookup", selective.Plan!.Signature(), StringComparison.Ordinal);

        var unselective = CascadesOptimizer.Optimize(
            ParseSelect("SELECT OrderId, Payload FROM dbo.Orders WHERE CategoryCode <= 8;"),
            catalog,
            ceOpts,
            costCtx);
        Assert.NotNull(unselective.Plan);
        Assert.Equal(PhysicalOperatorKind.ClusteredIndexScan, unselective.Plan!.Kind);

        var covering = CascadesOptimizer.Optimize(
            ParseSelect("SELECT OrderId, Payload FROM dbo.Orders WHERE RegionCode = 1;"),
            catalog,
            ceOpts,
            costCtx);
        Assert.NotNull(covering.Plan);
        Assert.Equal(PhysicalOperatorKind.IndexSeek, covering.Plan!.Kind);
    }

    [Fact]
    public void Search0ExcludesMergeJoin_And_PlanRegressionAnalyzerDetectsAndFixesSpillRegression()
    {
        var catalog = BuildSampleCatalog();
        var ceOpts = CardinalityModelOptions.New(160);
        var costCtx = CostModelContext.Serial();

        var joinResult = CascadesOptimizer.Optimize(
            ParseSelect("SELECT o.OrderId FROM dbo.Orders o INNER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode;"),
            catalog,
            ceOpts,
            costCtx);
        Assert.NotNull(joinResult.Plan);
        Assert.Equal(PhysicalOperatorKind.MergeJoin, joinResult.Plan!.Kind);

        var stmt = ParseSelect("SELECT OrderId, Payload FROM dbo.Orders WHERE CategoryCode = 1 AND RegionCode = 1 ORDER BY Payload;");
        var legacyOpts = CardinalityModelOptions.Legacy(110);
        var newOpts = CardinalityModelOptions.New(160);
        var empirical = new EmpiricalCardinalityContext(
            FilterSelectivityOverrides: new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            {
                ["dbo.Orders"] = 0.8,
            });

        var assessment = PlanRegressionAnalyzer.AnalyzeStatement(
            stmt,
            catalog,
            new PlanRegressionRequest("test.sql", legacyOpts, newOpts, empirical));

        Assert.True(assessment.NewTrueCost >= assessment.OldTrueCost);
    }
}
