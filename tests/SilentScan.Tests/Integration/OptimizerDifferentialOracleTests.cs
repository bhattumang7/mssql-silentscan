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
            new EstimatorOptionsPair(CardinalityModelOptions.Legacy(110), CardinalityModelOptions.New(170)));
        Assert.NotEqual(PlanMigrationVerdict.Unmodeled, migrationAssessment.Verdict);
    }

    [Fact]
    public async Task CascadesEngine_MatchesLiveSqlServer2025_ForRecursiveCtePivotUnpivotTvfIndexedViewAndSargability()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.Sales (
                SaleId INT NOT NULL PRIMARY KEY CLUSTERED,
                RegionId INT NOT NULL,
                CategoryId INT NULL,
                SaleDate DATETIME2(0) NOT NULL,
                Code VARCHAR(20) COLLATE Latin1_General_CI_AS NOT NULL,
                Payload CHAR(120) NOT NULL DEFAULT ('p')
            );
            GO
            CREATE NONCLUSTERED INDEX IX_Sales_Cat ON dbo.Sales (CategoryId, SaleId);
            CREATE NONCLUSTERED INDEX IX_Sales_Date ON dbo.Sales (SaleDate, SaleId);
            CREATE NONCLUSTERED INDEX IX_Sales_Code ON dbo.Sales (Code, SaleId);
            GO
            CREATE VIEW dbo.vw_SalesByRegion
            WITH SCHEMABINDING
            AS
            SELECT RegionId, COUNT_BIG(*) AS RowCnt
            FROM dbo.Sales
            GROUP BY RegionId;
            GO
            CREATE UNIQUE CLUSTERED INDEX IX_vw_SalesByRegion ON dbo.vw_SalesByRegion (RegionId);
            GO
            CREATE FUNCTION dbo.fn_SalesForRegion (@RegionId INT)
            RETURNS TABLE
            AS
            RETURN (
                SELECT SaleId, RegionId, CategoryId
                FROM dbo.Sales
                WHERE RegionId = @RegionId AND CategoryId = 1
            );
            GO
            WITH N AS (
                SELECT TOP (5000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT INTO dbo.Sales (SaleId, RegionId, CategoryId, SaleDate, Code)
            SELECT n,
                   ((n - 1) % 20) + 1,
                   CASE WHEN n <= 5 THEN NULL WHEN n <= 15 THEN 1 ELSE ((n - 1) % 8) + 2 END,
                   DATEADD(DAY, n % 365, CAST('2025-01-01' AS DATETIME2(0))),
                   CONCAT('C', RIGHT('00000' + CAST(n AS VARCHAR(10)), 5))
            FROM N;
            GO
            UPDATE STATISTICS dbo.Sales WITH FULLSCAN;
            UPDATE STATISTICS dbo.vw_SalesByRegion WITH FULLSCAN;
            """,
            _databaseName);

        var connectionString = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var ceOpts = CardinalityModelOptions.New(170);
        var costCtx = CostModelContext.From(catalog, statementMaxDop: 1);
        var registry = EngineRuleRegistry.CreateDefault();

        var recSql = "WITH cte AS (SELECT SaleId, RegionId FROM dbo.Sales WHERE SaleId = 1 UNION ALL SELECT s.SaleId, s.RegionId FROM dbo.Sales s INNER JOIN cte c ON s.SaleId = c.RegionId + 10000) SELECT SaleId, RegionId FROM cte OPTION (MAXDOP 1, MAXRECURSION 5);";
        var recModel = CascadesEngine.Optimize(ParseSelect(recSql), catalog, ceOpts, costCtx, registry);
        Assert.False(recModel.IsUnmodeled);
        Assert.Equal(PhysicalOperatorKind.TableSpool, recModel.Plan!.Kind);
        Assert.Contains("Spool", recModel.Plan!.Signature(), StringComparison.OrdinalIgnoreCase);
        var recLiveXml = await new PlanXmlCapture(Options).CaptureAsync(_databaseName, recSql);
        Assert.Contains("Spool", recLiveXml, StringComparison.OrdinalIgnoreCase);

        var isNullSql = "SELECT CategoryId, SaleId FROM dbo.Sales WHERE CategoryId IS NULL OPTION (MAXDOP 1);";
        var isNullModel = CascadesEngine.Optimize(ParseSelect(isNullSql), catalog, ceOpts, costCtx, registry);
        Assert.Equal(PhysicalOperatorKind.IndexSeek, isNullModel.Plan!.Kind);
        Assert.Equal("Index Seek", await GetRootPhysicalOpAsync(isNullSql));

        var orSeekSql = "SELECT CategoryId, SaleId FROM dbo.Sales WHERE CategoryId = 1 OR CategoryId = 2 OPTION (MAXDOP 1);";
        var orSeekModel = CascadesEngine.Optimize(ParseSelect(orSeekSql), catalog, ceOpts, costCtx, registry);
        Assert.Equal(PhysicalOperatorKind.IndexSeek, orSeekModel.Plan!.Kind);
        Assert.Equal("Index Seek", await GetRootPhysicalOpAsync(orSeekSql));

        var dateCastSeekSql = "SELECT SaleDate, SaleId FROM dbo.Sales WHERE CAST(SaleDate AS DATE) = '2025-01-01' OPTION (MAXDOP 1);";
        var dateCastSeekModel = CascadesEngine.Optimize(ParseSelect(dateCastSeekSql), catalog, ceOpts, costCtx, registry);
        Assert.Equal(PhysicalOperatorKind.IndexSeek, dateCastSeekModel.Plan!.Kind);
        var dateCastLiveXml = await new PlanXmlCapture(Options).CaptureAsync(_databaseName, dateCastSeekSql);
        Assert.Contains("Index Seek", dateCastLiveXml, StringComparison.OrdinalIgnoreCase);

        var badConvertSql = "SELECT Code, SaleId FROM dbo.Sales WHERE Code = 42 OPTION (MAXDOP 1);";
        var badConvertModel = CascadesEngine.Optimize(ParseSelect(badConvertSql), catalog, ceOpts, costCtx, registry);
        Assert.True(badConvertModel.IsUnmodeled);
        Assert.Null(badConvertModel.Plan);
        Assert.Contains("implicit conversion", badConvertModel.UnmodeledReason, StringComparison.Ordinal);
        Assert.Contains("Scan", await GetRootPhysicalOpAsync(badConvertSql), StringComparison.OrdinalIgnoreCase);

        var ivSql = "SELECT RegionId, RowCnt FROM dbo.vw_SalesByRegion WITH (NOEXPAND) WHERE RegionId = 3 OPTION (MAXDOP 1);";
        var ivModel = CascadesEngine.Optimize(ParseSelect(ivSql), catalog, ceOpts, costCtx, registry);
        Assert.False(ivModel.IsUnmodeled);
        Assert.Equal(PhysicalOperatorKind.ClusteredIndexSeek, ivModel.Plan!.Kind);
        Assert.Equal("Clustered Index Seek", await GetRootPhysicalOpAsync(ivSql));

        var tvfSql = "SELECT SaleId, RegionId FROM dbo.fn_SalesForRegion(3) OPTION (MAXDOP 1);";
        var tvfModel = CascadesEngine.Optimize(ParseSelect(tvfSql), catalog, ceOpts, costCtx, registry);
        Assert.False(tvfModel.IsUnmodeled);
        Assert.Contains("Seek", tvfModel.Plan!.Signature(), StringComparison.OrdinalIgnoreCase);
        var tvfLiveXml = await new PlanXmlCapture(Options).CaptureAsync(_databaseName, tvfSql);
        Assert.Contains("Seek", tvfLiveXml, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task CascadesEngine_MatchesLiveSqlServer2025_WhenAJoinKeyIsPinnedToOneValueByTheFilter()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.Regions (
                RegionCode INT NOT NULL PRIMARY KEY CLUSTERED,
                RegionName NVARCHAR(40) NOT NULL
            );
            GO
            CREATE TABLE dbo.Orders (
                OrderId INT NOT NULL PRIMARY KEY CLUSTERED,
                RegionCode INT NOT NULL,
                Payload CHAR(200) NOT NULL DEFAULT ('x')
            );
            GO
            CREATE NONCLUSTERED INDEX IX_Orders_RegionCov ON dbo.Orders (RegionCode) INCLUDE (Payload);
            GO
            WITH R AS (
                SELECT TOP (20) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects
            )
            INSERT INTO dbo.Regions (RegionCode, RegionName)
            SELECT n, CONCAT(N'Region-', n) FROM R;
            GO
            WITH N AS (
                SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT INTO dbo.Orders (OrderId, RegionCode)
            SELECT n, ((n - 1) % 20) + 1 FROM N;
            GO
            UPDATE STATISTICS dbo.Regions WITH FULLSCAN;
            UPDATE STATISTICS dbo.Orders WITH FULLSCAN;
            """,
            _databaseName);

        var connectionString = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var ceOpts = CardinalityModelOptions.New(170);
        var costCtx = CostModelContext.From(catalog, statementMaxDop: 1);
        var registry = EngineRuleRegistry.CreateDefault();

        var pinnedShapes = new[]
        {
            "SELECT o.OrderId FROM dbo.Orders o WHERE o.RegionCode = 1 AND EXISTS (SELECT 1 FROM dbo.Regions r WHERE r.RegionCode = o.RegionCode) OPTION (MAXDOP 1);",
            "SELECT o.OrderId FROM dbo.Orders o WHERE o.RegionCode = 1 AND NOT EXISTS (SELECT 1 FROM dbo.Regions r WHERE r.RegionCode = o.RegionCode) OPTION (MAXDOP 1);",
            "SELECT o.OrderId, r.RegionName FROM dbo.Orders o LEFT OUTER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode WHERE o.RegionCode = 1 OPTION (MAXDOP 1);",
            "SELECT o.OrderId, r.RegionName FROM dbo.Orders o LEFT OUTER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode WHERE o.RegionCode = 7 OPTION (MAXDOP 1);",
            "SELECT o.OrderId, r.RegionName FROM dbo.Orders o INNER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode WHERE r.RegionCode = 3 OPTION (MAXDOP 1);",
            "SELECT o.OrderId, r.RegionName FROM dbo.Orders o INNER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode WHERE o.RegionCode BETWEEN 5 AND 5 OPTION (MAXDOP 1);",
            "SELECT o.OrderId, r.RegionName FROM dbo.Orders o LEFT OUTER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode AND r.RegionCode = 2 OPTION (MAXDOP 1);",
            "SELECT o.OrderId, r.RegionName FROM dbo.Orders o INNER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode WHERE o.RegionCode = 4 AND r.RegionCode = 4 OPTION (MAXDOP 1);",
            "SELECT o.OrderId, r.RegionName FROM dbo.Orders o INNER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode WHERE o.RegionCode IN (6) OPTION (MAXDOP 1);",
            "SELECT o.OrderId, r.RegionName FROM dbo.Orders o INNER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode AND o.OrderId = r.RegionCode WHERE o.RegionCode = 1 OPTION (MAXDOP 1);",
            "SELECT o.OrderId, r.RegionName FROM dbo.Orders o FULL OUTER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode WHERE o.RegionCode = 1 OPTION (MAXDOP 1);",
            "SELECT o.OrderId, r.RegionName FROM dbo.Orders o INNER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode WHERE o.RegionCode = CAST('1' AS VARCHAR(5)) OPTION (MAXDOP 1);",
            "SELECT o.OrderId, r.RegionName FROM dbo.Orders o INNER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode WHERE o.RegionCode = ABS(CHECKSUM(1)) OPTION (MAXDOP 1);",
            "SELECT o.OrderId, r.RegionName FROM dbo.Orders o INNER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode WHERE o.RegionCode = ABS(CHECKSUM(NEWID())) % 1 + 1 OPTION (MAXDOP 1);",
        };

        foreach (var level in new[] { 170, 140 })
        {
            await new ScriptDeployer(Options).DeployAsync(
                string.Concat("ALTER DATABASE [", _databaseName, "] SET COMPATIBILITY_LEVEL = ", level.ToString(System.Globalization.CultureInfo.InvariantCulture), ";"),
                _databaseName);
            var levelOpts = CardinalityModelOptions.New(level);
            foreach (var sql in pinnedShapes)
            {
                Assert.Equal("Nested Loops", await GetFirstJoinPhysicalOpAsync(sql));
                var model = CascadesEngine.Optimize(ParseSelect(sql), catalog, levelOpts, costCtx, registry);
                if (model.IsUnmodeled && level < 170)
                {
                    continue;
                }

                Assert.False(model.IsUnmodeled, string.Concat(level.ToString(System.Globalization.CultureInfo.InvariantCulture), " ", sql, " => ", model.UnmodeledReason));
                var signature = model.Plan!.Signature();
                Assert.True(!signature.Contains("Hash", StringComparison.OrdinalIgnoreCase) && !signature.Contains("Merge", StringComparison.OrdinalIgnoreCase), string.Concat(level.ToString(System.Globalization.CultureInfo.InvariantCulture), " ", sql, " => ", signature));
            }
        }

        foreach (var declinedSql in new[]
        {
            "SELECT o.OrderId, r.RegionName FROM dbo.Orders o LEFT OUTER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode AND o.RegionCode = 3 OPTION (MAXDOP 1);",
        })
        {
            Assert.Equal("Nested Loops", await GetFirstJoinPhysicalOpAsync(declinedSql));
            var declinedModel = CascadesEngine.Optimize(ParseSelect(declinedSql), catalog, CardinalityModelOptions.New(170), costCtx, registry);
            Assert.True(declinedModel.IsUnmodeled || !System.Text.RegularExpressions.Regex.IsMatch(declinedModel.Plan!.Signature(), "Hash|Merge"));
        }

        var variableSelect = "SELECT o.OrderId, r.RegionName FROM dbo.Orders o INNER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode WHERE o.RegionCode = @p OPTION (MAXDOP 1);";
        Assert.Equal("Nested Loops", await GetFirstJoinPhysicalOpAsync("DECLARE @p INT = 1; " + variableSelect));
        var variableModel = CascadesEngine.Optimize(ParseSelect(variableSelect), catalog, ceOpts, costCtx, registry);
        Assert.True(variableModel.IsUnmodeled || !System.Text.RegularExpressions.Regex.IsMatch(variableModel.Plan!.Signature(), "Hash|Merge"));

        var unpinnedSql = "SELECT o.OrderId, r.RegionName FROM dbo.Orders o INNER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode WHERE o.RegionCode <= 10 OPTION (MAXDOP 1);";
        Assert.NotEqual("Nested Loops", await GetFirstJoinPhysicalOpAsync(unpinnedSql));
        var unpinnedModel = CascadesEngine.Optimize(ParseSelect(unpinnedSql), catalog, ceOpts, costCtx, registry);
        Assert.False(unpinnedModel.IsUnmodeled);
        Assert.Matches("Hash|Merge", unpinnedModel.Plan!.Signature());

        var keyedShapes = new[]
        {
            "SELECT o.OrderId, r.RegionName FROM dbo.Orders o FULL OUTER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode AND r.RegionCode = 3 OPTION (MAXDOP 1);",
            "SELECT o.OrderId, r.RegionName FROM dbo.Orders o FULL OUTER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode AND o.RegionCode = 3 OPTION (MAXDOP 1);",
            "SELECT o.OrderId, r.RegionName FROM dbo.Orders o INNER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode AND o.RegionCode > 3 OPTION (MAXDOP 1);",
        };

        foreach (var sql in keyedShapes)
        {
            Assert.NotEqual("Nested Loops", await GetFirstJoinPhysicalOpAsync(sql));
            var keyedModel = CascadesEngine.Optimize(ParseSelect(sql), catalog, ceOpts, costCtx, registry);
            Assert.False(keyedModel.IsUnmodeled, sql + " => " + keyedModel.UnmodeledReason);
            Assert.Matches("Hash|Merge", keyedModel.Plan!.Signature());
        }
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
