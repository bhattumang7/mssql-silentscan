using System.Xml.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Optimizer.Engine.Migration;
using SilentScan.Core.Optimizer.Migration;
using SilentScan.Core.Parsing;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;
using SilentScan.Verify.Oracle;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class OptimizerDifferentialOracleTests : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private readonly string _databaseName = $"{nameof(OptimizerDifferentialOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync() => await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    [Fact]
    public async Task CascadesEngine_MatchesLiveSqlServer2025_AcrossAccessJoinOuterCollapseAndWindowShapes()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.Countries (
                CountryCode INT NOT NULL PRIMARY KEY CLUSTERED,
                CountryName NVARCHAR(40) NOT NULL
            );
            GO
            CREATE TABLE dbo.Regions (
                RegionCode INT NOT NULL PRIMARY KEY CLUSTERED,
                CountryCode INT NOT NULL,
                RegionName NVARCHAR(40) NOT NULL
            );
            GO
            CREATE TABLE dbo.Orders (
                OrderId INT NOT NULL PRIMARY KEY CLUSTERED,
                RegionCode INT NOT NULL,
                CategoryCode INT NULL,
                Payload CHAR(200) NOT NULL DEFAULT ('x'),
                CONSTRAINT CK_Orders_Category CHECK (CategoryCode IS NULL OR CategoryCode BETWEEN 1 AND 10)
            );
            GO
            CREATE NONCLUSTERED INDEX IX_Orders_Cat ON dbo.Orders (CategoryCode, OrderId);
            CREATE NONCLUSTERED INDEX IX_Orders_RegionCov ON dbo.Orders (RegionCode) INCLUDE (Payload);
            CREATE NONCLUSTERED INDEX IX_Orders_Active ON dbo.Orders (RegionCode) WHERE CategoryCode = 1;
            GO
            WITH C AS (
                SELECT TOP (5) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects
            )
            INSERT INTO dbo.Countries (CountryCode, CountryName)
            SELECT n, CONCAT(N'Country-', n) FROM C;
            GO
            WITH R AS (
                SELECT TOP (20) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects
            )
            INSERT INTO dbo.Regions (RegionCode, CountryCode, RegionName)
            SELECT n, ((n - 1) % 5) + 1, CONCAT(N'Region-', n) FROM R;
            GO
            WITH N AS (
                SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT INTO dbo.Orders (OrderId, RegionCode, CategoryCode)
            SELECT n,
                   ((n - 1) % 20) + 1,
                   CASE WHEN n <= 10 THEN 1 ELSE ((n - 1) % 9) + 2 END
            FROM N;
            GO
            UPDATE STATISTICS dbo.Countries WITH FULLSCAN;
            UPDATE STATISTICS dbo.Regions WITH FULLSCAN;
            UPDATE STATISTICS dbo.Orders WITH FULLSCAN;
            """,
            _databaseName);

        var connectionString = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var ceOpts = CardinalityModelOptions.New(170);
        var costCtx = CostModelContext.From(catalog, statementMaxDop: 1);
        var registry = EngineRuleRegistry.CreateDefault();

        var pkSql = "SELECT OrderId, Payload FROM dbo.Orders WHERE OrderId = 42 OPTION (MAXDOP 1);";
        var pkModel = CascadesEngine.Optimize(ParseSelect(pkSql), catalog, ceOpts, costCtx, registry);
        Assert.Equal(PhysicalOperatorKind.ClusteredIndexSeek, pkModel.Plan!.Kind);
        Assert.Equal("Clustered Index Seek", await GetRootPhysicalOpAsync(pkSql));

        var scanSql = "SELECT OrderId, CategoryCode, Payload FROM dbo.Orders OPTION (MAXDOP 1);";
        var scanModel = CascadesEngine.Optimize(ParseSelect(scanSql), catalog, ceOpts, costCtx, registry);
        Assert.Equal(PhysicalOperatorKind.ClusteredIndexScan, scanModel.Plan!.Kind);
        Assert.Equal("Clustered Index Scan", await GetRootPhysicalOpAsync(scanSql));

        var covScanSql = "SELECT RegionCode, Payload FROM dbo.Orders OPTION (MAXDOP 1);";
        var covScanModel = CascadesEngine.Optimize(ParseSelect(covScanSql), catalog, ceOpts, costCtx, registry);
        Assert.Equal(PhysicalOperatorKind.IndexScan, covScanModel.Plan!.Kind);
        Assert.Equal("Index Scan", await GetRootPhysicalOpAsync(covScanSql));

        var catSeekSql = "SELECT CategoryCode, OrderId FROM dbo.Orders WHERE CategoryCode = 1 AND OrderId IN (1, 2, 3) OPTION (MAXDOP 1);";
        var catSeekModel = CascadesEngine.Optimize(ParseSelect(catSeekSql), catalog, ceOpts, costCtx, registry);
        Assert.Equal(PhysicalOperatorKind.IndexSeek, catSeekModel.Plan!.Kind);
        Assert.Equal("Index Seek", await GetRootPhysicalOpAsync(catSeekSql));

        var orderedPkSql = "SELECT OrderId, Payload FROM dbo.Orders ORDER BY OrderId OPTION (MAXDOP 1);";
        var orderedPkModel = CascadesEngine.Optimize(ParseSelect(orderedPkSql), catalog, ceOpts, costCtx, registry);
        Assert.Equal(PhysicalOperatorKind.ClusteredIndexScan, orderedPkModel.Plan!.Kind);
        Assert.Equal("Clustered Index Scan", await GetRootPhysicalOpAsync(orderedPkSql));

        var sortSql = "SELECT OrderId, Payload FROM dbo.Orders ORDER BY Payload OPTION (MAXDOP 1);";
        var sortModel = CascadesEngine.Optimize(ParseSelect(sortSql), catalog, ceOpts, costCtx, registry);
        Assert.Equal(PhysicalOperatorKind.Sort, sortModel.Plan!.Kind);
        Assert.Equal("Sort", await GetRootPhysicalOpAsync(sortSql));

        var topSql = "SELECT TOP (10) OrderId, Payload FROM dbo.Orders ORDER BY OrderId OPTION (MAXDOP 1);";
        var topModel = CascadesEngine.Optimize(ParseSelect(topSql), catalog, ceOpts, costCtx, registry);
        Assert.Equal(PhysicalOperatorKind.Top, topModel.Plan!.Kind);
        Assert.Equal("Top", await GetRootPhysicalOpAsync(topSql));

        var lojKeepSql = "SELECT o.OrderId, r.RegionName FROM dbo.Orders o LEFT OUTER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode WHERE o.RegionCode = 1 OPTION (MAXDOP 1);";
        var lojKeepModel = CascadesEngine.Optimize(ParseSelect(lojKeepSql), catalog, ceOpts, costCtx, registry);
        Assert.Contains("LeftOuter", lojKeepModel.Plan!.Signature());
        Assert.Equal("Left Outer Join", await GetFirstJoinLogicalOpAsync(lojKeepSql));

        var lojCollapseSql = "SELECT o.OrderId, r.RegionName FROM dbo.Orders o LEFT OUTER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode WHERE r.RegionCode = 1 OPTION (MAXDOP 1);";
        var lojCollapseModel = CascadesEngine.Optimize(ParseSelect(lojCollapseSql), catalog, ceOpts, costCtx, registry);
        Assert.Contains("Inner", lojCollapseModel.Plan!.Signature());
        Assert.Equal("Inner Join", await GetFirstJoinLogicalOpAsync(lojCollapseSql));

        var unionSql = "SELECT OrderId FROM dbo.Orders WHERE OrderId <= 10 UNION ALL SELECT RegionCode FROM dbo.Regions OPTION (MAXDOP 1);";
        var unionModel = CascadesEngine.Optimize(ParseSelect(unionSql), catalog, ceOpts, costCtx, registry);
        Assert.Equal(PhysicalOperatorKind.Concatenation, unionModel.Plan!.Kind);
        Assert.Equal("Concatenation", await GetRootPhysicalOpAsync(unionSql));

        var winSql = "SELECT OrderId, ROW_NUMBER() OVER (PARTITION BY RegionCode ORDER BY OrderId) AS rn FROM dbo.Orders OPTION (MAXDOP 1);";
        var winModel = CascadesEngine.Optimize(ParseSelect(winSql), catalog, ceOpts, costCtx, registry);
        Assert.False(winModel.IsUnmodeled);
        Assert.NotNull(winModel.Plan);

        var ckContradictionSql = "SELECT OrderId FROM dbo.Orders WHERE CategoryCode = 99 OPTION (MAXDOP 1);";
        var ckContradictionModel = CascadesEngine.Optimize(ParseSelect(ckContradictionSql), catalog, ceOpts, costCtx, registry);
        Assert.Equal("Constant Scan", ckContradictionModel.Plan!.Description);
        Assert.Equal("Constant Scan", await GetRootPhysicalOpAsync(ckContradictionSql));

        var redundantLojSql = "SELECT o.OrderId FROM dbo.Orders o LEFT OUTER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode OPTION (MAXDOP 1);";
        var redundantLojModel = CascadesEngine.Optimize(ParseSelect(redundantLojSql), catalog, ceOpts, costCtx, registry);
        Assert.DoesNotContain("Join", redundantLojModel.Plan!.Signature(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Join", await GetRootPhysicalOpAsync(redundantLojSql), StringComparison.OrdinalIgnoreCase);

        var distinctPkSql = "SELECT DISTINCT OrderId FROM dbo.Orders OPTION (MAXDOP 1);";
        var distinctPkModel = CascadesEngine.Optimize(ParseSelect(distinctPkSql), catalog, ceOpts, costCtx, registry);
        Assert.DoesNotContain("Aggregate", distinctPkModel.Plan!.Signature(), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Aggregate", await GetRootPhysicalOpAsync(distinctPkSql), StringComparison.OrdinalIgnoreCase);

        var topNSortSql = "SELECT TOP (10) OrderId, Payload FROM dbo.Orders ORDER BY Payload OPTION (MAXDOP 1);";
        var topNSortModel = CascadesEngine.Optimize(ParseSelect(topNSortSql), catalog, ceOpts, costCtx, registry);
        Assert.Equal(PhysicalOperatorKind.Sort, topNSortModel.Plan!.Kind);
        Assert.Equal("Sort", await GetRootPhysicalOpAsync(topNSortSql));

        var intersectSql = "SELECT RegionCode FROM dbo.Orders INTERSECT SELECT RegionCode FROM dbo.Regions OPTION (MAXDOP 1);";
        var intersectModel = CascadesEngine.Optimize(ParseSelect(intersectSql), catalog, ceOpts, costCtx, registry);
        Assert.Contains("LeftSemi", intersectModel.Plan!.Signature(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Left Semi Join", await GetFirstJoinLogicalOpAsync(intersectSql));

        var exceptSql = "SELECT RegionCode FROM dbo.Regions EXCEPT SELECT RegionCode FROM dbo.Orders OPTION (MAXDOP 1);";
        var exceptModel = CascadesEngine.Optimize(ParseSelect(exceptSql), catalog, ceOpts, costCtx, registry);
        Assert.Contains("LeftAntiSemi", exceptModel.Plan!.Signature(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Left Anti Semi Join", await GetFirstJoinLogicalOpAsync(exceptSql));

        var skewedCeSql = "SELECT OrderId FROM dbo.Orders WHERE CategoryCode = 1 OPTION (MAXDOP 1, USE HINT('FORCE_DEFAULT_CARDINALITY_ESTIMATION'));";
        var skewedCeModel = CascadesEngine.Optimize(ParseSelect(skewedCeSql), catalog, ceOpts, costCtx, registry);
        var skewedServerRows = await GetRootEstimateRowsAsync(skewedCeSql);
        Assert.InRange(skewedCeModel.Plan!.EstimatedRows, skewedServerRows * 0.5, skewedServerRows * 1.5);

        var legacyCeSql = "SELECT OrderId FROM dbo.Orders WHERE CategoryCode = 5 AND RegionCode = 1 OPTION (MAXDOP 1, USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION'));";
        var legacyCeModel = CascadesEngine.Optimize(ParseSelect(legacyCeSql), catalog, CardinalityModelOptions.Legacy(110), costCtx, registry);
        var legacyServerRows = await GetRootEstimateRowsAsync(legacyCeSql);
        Assert.InRange(legacyCeModel.Plan!.EstimatedRows, legacyServerRows * 0.5, legacyServerRows * 2.0);

        var applySql = "SELECT r.RegionCode, x.OrderId FROM dbo.Regions r CROSS APPLY (SELECT TOP (1) o.OrderId FROM dbo.Orders o WHERE o.RegionCode = r.RegionCode ORDER BY o.OrderId) x OPTION (MAXDOP 1);";
        var applyModel = CascadesEngine.Optimize(ParseSelect(applySql), catalog, ceOpts, costCtx, registry);
        Assert.False(applyModel.IsUnmodeled);
        Assert.NotNull(applyModel.Plan);
        Assert.Equal("Nested Loops", await GetFirstJoinPhysicalOpAsync(applySql));

        var migrationStmt = ParseSelect("SELECT o.OrderId, r.RegionName FROM dbo.Orders o INNER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode WHERE o.CategoryCode = 5 OPTION (MAXDOP 1);");
        var migrationAssessment = EngineMigrationEvaluator.EvaluateStatement(
            migrationStmt,
            catalog,
            "oracle_migration.sql",
            CardinalityModelOptions.Legacy(110),
            CardinalityModelOptions.New(170));
        Assert.NotEqual(PlanMigrationVerdict.Unmodeled, migrationAssessment.Verdict);
    }

    private async Task<string> GetFirstJoinPhysicalOpAsync(string sql)
    {
        var xml = await new PlanXmlCapture(Options).CaptureAsync(_databaseName, sql);
        var doc = XDocument.Parse(xml);
        XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
        var joinRelOp = doc.Descendants(ns + "RelOp")
            .First(e => e.Attribute("LogicalOp")!.Value.Contains("Join", StringComparison.OrdinalIgnoreCase));
        return joinRelOp.Attribute("PhysicalOp")!.Value;
    }

    private static SelectStatement ParseSelect(string sql)
    {
        var parsed = SqlScriptParser.ParseText("oracle.sql", sql);
        Assert.False(parsed.HasErrors);
        return Assert.IsType<SelectStatement>(((TSqlScript)parsed.Fragment!).Batches[0].Statements[0]);
    }

    private async Task<string> GetRootPhysicalOpAsync(string sql)
    {
        var xml = await new PlanXmlCapture(Options).CaptureAsync(_databaseName, sql);
        var doc = XDocument.Parse(xml);
        XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
        var rootRelOp = doc.Descendants(ns + "RelOp").First();
        return rootRelOp.Attribute("PhysicalOp")!.Value;
    }

    private async Task<double> GetRootEstimateRowsAsync(string sql)
    {
        var xml = await new PlanXmlCapture(Options).CaptureAsync(_databaseName, sql);
        var doc = XDocument.Parse(xml);
        XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
        var rootRelOp = doc.Descendants(ns + "RelOp").First();
        return double.Parse(rootRelOp.Attribute("EstimateRows")!.Value, System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task<string> GetFirstJoinLogicalOpAsync(string sql)
    {
        var xml = await new PlanXmlCapture(Options).CaptureAsync(_databaseName, sql);
        var doc = XDocument.Parse(xml);
        XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
        var joinRelOp = doc.Descendants(ns + "RelOp")
            .First(e => e.Attribute("LogicalOp")!.Value.Contains("Join", StringComparison.OrdinalIgnoreCase));
        return joinRelOp.Attribute("LogicalOp")!.Value;
    }
}
