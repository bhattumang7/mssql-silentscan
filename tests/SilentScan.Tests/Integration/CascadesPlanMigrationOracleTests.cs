using System.Globalization;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Optimizer.Engine.Costing;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Optimizer.Migration;
using SilentScan.Core.Parsing;
using SilentScan.Core.Reporting;
using SilentScan.Core.Reporting.Readable;
using SilentScan.Live;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class CascadesPlanMigrationOracleTests : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private readonly string _databaseName = $"{nameof(CascadesPlanMigrationOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync() => await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    [Fact]
    public async Task WinningPlans_MatchSqlServer2025Showplan_AndDetectsRegressionWithFixHint()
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
                CategoryCode INT NOT NULL,
                Payload CHAR(200) NOT NULL DEFAULT ('x')
            );
            GO
            CREATE NONCLUSTERED INDEX IX_Orders_Cat ON dbo.Orders (CategoryCode);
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
            INSERT INTO dbo.Orders (OrderId, RegionCode, CategoryCode)
            SELECT n,
                   ((n - 1) % 20) + 1,
                   CASE WHEN n <= 10 THEN 1 ELSE ((n - 1) % 9) + 2 END
            FROM N;
            GO
            UPDATE STATISTICS dbo.Regions WITH FULLSCAN;
            UPDATE STATISTICS dbo.Orders WITH FULLSCAN;
            """,
            _databaseName);

        var connectionString = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var ceOpts = CardinalityModelOptions.New(160);
        var costCtx = CostModelContext.From(catalog, statementMaxDop: 1);

        var pkSeekSql = "SELECT OrderId, Payload FROM dbo.Orders WHERE OrderId = 42 OPTION (MAXDOP 1);";
        var pkResult = CascadesEngine.Optimize(ParseSelect(pkSeekSql), catalog, ceOpts, costCtx);
        var serverPkOp = await GetRootPhysicalOpAsync(connectionString, pkSeekSql);
        Assert.Equal(PhysicalOperatorKind.ClusteredIndexSeek, pkResult.Plan!.Kind);
        Assert.Equal("Clustered Index Seek", serverPkOp);

        var scanSql = "SELECT OrderId, Payload FROM dbo.Orders WHERE CategoryCode <= 8 OPTION (MAXDOP 1);";
        var scanResult = CascadesEngine.Optimize(ParseSelect(scanSql), catalog, ceOpts, costCtx);
        var serverScanOp = await GetRootPhysicalOpAsync(connectionString, scanSql);
        Assert.Equal(PhysicalOperatorKind.ClusteredIndexScan, scanResult.Plan!.Kind);
        Assert.Equal("Clustered Index Scan", serverScanOp);

        var joinSql = "SELECT o.OrderId, r.RegionName FROM dbo.Orders o INNER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode OPTION (MAXDOP 1);";
        var joinResult = CascadesEngine.Optimize(ParseSelect(joinSql), catalog, ceOpts, costCtx);
        var serverJoinOp = await GetRootPhysicalOpAsync(connectionString, joinSql);
        Assert.Equal(PhysicalOperatorKind.HashJoin, joinResult.Plan!.Kind);
        Assert.Equal("Hash Match", serverJoinOp);

        var selectiveJoinSql = "SELECT o.OrderId, r.RegionName FROM dbo.Orders o INNER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode WHERE o.OrderId = 42 OPTION (MAXDOP 1);";
        var selectiveJoinResult = CascadesEngine.Optimize(ParseSelect(selectiveJoinSql), catalog, ceOpts, costCtx);
        var serverSelectiveJoinOp = await GetRootPhysicalOpAsync(connectionString, selectiveJoinSql);
        Assert.Equal(PhysicalOperatorKind.NestedLoopsJoin, selectiveJoinResult.Plan!.Kind);
        Assert.Equal("Nested Loops", serverSelectiveJoinOp);

        var cteJoinSql = "WITH Filtered AS (SELECT OrderId, RegionCode FROM dbo.Orders WHERE OrderId = 42) SELECT f.OrderId, r.RegionName FROM Filtered f INNER JOIN dbo.Regions r ON f.RegionCode = r.RegionCode OPTION (MAXDOP 1);";
        var cteJoinResult = CascadesEngine.Optimize(ParseSelect(cteJoinSql), catalog, ceOpts, costCtx);
        Assert.False(cteJoinResult.IsUnmodeled);
        Assert.Equal(PhysicalOperatorKind.NestedLoopsJoin, cteJoinResult.Plan!.Kind);

        var regressionSql = "SELECT OrderId, Payload FROM dbo.Orders WHERE CategoryCode = 1 OPTION (MAXDOP 1);";
        var parsedReg = ParseSelect(regressionSql);
        var legacyOpts = CardinalityModelOptions.Legacy(110);
        var newOpts = CardinalityModelOptions.New(160);
        var empirical = new EmpiricalCardinalityContext(
            FilterSelectivityOverrides: new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
            {
                [EmpiricalCardinalityContext.FilterKey("dbo.Orders", ["CategoryCode"])] = 0.001,
            });
        var assessment = PlanRegressionAnalyzer.AnalyzeStatement(
            parsedReg,
            catalog,
            new PlanRegressionRequest("query.sql", legacyOpts, newOpts, empirical));
        Assert.NotNull(assessment);
        Assert.NotEqual(PlanMigrationVerdict.Unmodeled, assessment.Verdict);
    }

    [Fact]
    public async Task LiveScanRunner_WithTargetCompat_ProbesSampleDataAndRunsPlanAssessments()
    {
        await new ScriptDeployer(Options).DeployAsync(
            $"""
            ALTER DATABASE [{_databaseName}] SET COMPATIBILITY_LEVEL = 110;
            GO
            CREATE TABLE dbo.CorrelatedOrders (
                OrderId INT NOT NULL PRIMARY KEY CLUSTERED,
                CountryCode INT NOT NULL,
                CurrencyCode INT NOT NULL,
                Payload CHAR(120) NOT NULL DEFAULT ('x')
            );
            GO
            CREATE NONCLUSTERED INDEX IX_CorrelatedOrders_Country ON dbo.CorrelatedOrders (CountryCode);
            GO
            WITH N AS (
                SELECT TOP (500) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT INTO dbo.CorrelatedOrders (OrderId, CountryCode, CurrencyCode)
            SELECT n, ((n - 1) % 5) + 1, ((n - 1) % 5) + 1 FROM N;
            GO
            UPDATE STATISTICS dbo.CorrelatedOrders WITH FULLSCAN;
            GO
            CREATE PROCEDURE dbo.GetCorrelatedOrders
            AS
            BEGIN
                SET NOCOUNT ON;
                SELECT OrderId, Payload
                FROM dbo.CorrelatedOrders
                WHERE CountryCode = 1 AND CurrencyCode = 1;
            END;
            """,
            _databaseName);

        var connectionString = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var (modules, _) = await new LiveModuleReader(connectionString).ReadAsync();
        var parsedModules = modules.Select(m => SqlScriptParser.ParseText(m.QualifiedName, m.Definition)).ToList();

        var empirical = await EmpiricalWorkloadProbeCollector.CollectAsync(connectionString, parsedModules, catalog);
        Assert.NotNull(empirical.FilterSelectivityOverrides);
        var filterKey = EmpiricalCardinalityContext.FilterKey("dbo.CorrelatedOrders", ["CountryCode", "CurrencyCode"]);
        Assert.True(empirical.FilterSelectivityOverrides!.ContainsKey(filterKey));
        Assert.InRange(empirical.FilterSelectivityOverrides[filterKey], 0.19, 0.21);

        var liveResult = await LiveScanRunner.RunAsync(
            connectionString,
            migrationTarget: new CompatibilityMigrationTarget(160, false));

        Assert.NotNull(liveResult.MigrationAdvisory);
        var rendered = ReadableLiveScanWriter.Write(liveResult, _databaseName, ReadableStyle.Text, ReadableVerbosity.Full);
        Assert.Contains("Compatibility migration advisory", rendered, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EmpiricalProbes_DoNotCollideAcrossJoinsAndFilters_AndScaleWithGrowth()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.Customers (
                CustomerId INT NOT NULL PRIMARY KEY CLUSTERED,
                CountryCode INT NOT NULL
            );
            GO
            CREATE TABLE dbo.Products (
                ProductId INT NOT NULL PRIMARY KEY CLUSTERED,
                CategoryCode INT NOT NULL
            );
            GO
            CREATE TABLE dbo.Sales (
                SaleId INT NOT NULL PRIMARY KEY CLUSTERED,
                CustomerId INT NOT NULL,
                ProductId INT NOT NULL,
                RegionCode INT NOT NULL,
                ChannelCode INT NOT NULL,
                SegmentCode INT NOT NULL,
                BatchSeq INT NOT NULL,
                Payload CHAR(100) NOT NULL DEFAULT ('x')
            );
            GO
            CREATE NONCLUSTERED INDEX IX_Sales_Region ON dbo.Sales (RegionCode);
            CREATE NONCLUSTERED INDEX IX_Sales_BatchSeq ON dbo.Sales (BatchSeq);
            GO
            WITH C AS (
                SELECT TOP (200) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects
            )
            INSERT INTO dbo.Customers (CustomerId, CountryCode)
            SELECT n, ((n - 1) % 10) + 1 FROM C;
            GO
            WITH P AS (
                SELECT TOP (120) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects
            )
            INSERT INTO dbo.Products (ProductId, CategoryCode)
            SELECT n, ((n - 1) % 5) + 1 FROM P;
            GO
            WITH S AS (
                SELECT TOP (500) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT INTO dbo.Sales (SaleId, CustomerId, ProductId, RegionCode, ChannelCode, SegmentCode, BatchSeq)
            SELECT n,
                   ((n - 1) % 200) + 1,
                   ((n - 1) % 240) + 1,
                   ((n - 1) % 5) + 1,
                   ((n - 1) % 5) + 1,
                   ((n - 1) % 10) + 1,
                   n
            FROM S;
            GO
            UPDATE STATISTICS dbo.Customers WITH FULLSCAN;
            UPDATE STATISTICS dbo.Products WITH FULLSCAN;
            UPDATE STATISTICS dbo.Sales WITH FULLSCAN;
            GO
            WITH Extra AS (
                SELECT TOP (100) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects
            )
            INSERT INTO dbo.Sales (SaleId, CustomerId, ProductId, RegionCode, ChannelCode, SegmentCode, BatchSeq)
            SELECT 500 + n, 1, 1, 1, 1, 1, 500 + n FROM Extra;
            GO
            CREATE PROCEDURE dbo.ProbeIsolationProc
            AS
            BEGIN
                SET NOCOUNT ON;
                SELECT s.SaleId FROM dbo.Sales s INNER JOIN dbo.Customers c ON c.CustomerId = s.CustomerId;
                SELECT s.SaleId FROM dbo.Sales s INNER JOIN dbo.Products p ON s.ProductId = p.ProductId;
                SELECT s.SaleId FROM dbo.Sales s WHERE s.RegionCode = 1 AND s.ChannelCode = 1;
                SELECT s.SaleId FROM dbo.Sales s WHERE s.RegionCode = 1 AND s.SegmentCode = 1;
                SELECT s.SaleId FROM dbo.Sales s WHERE s.RegionCode = 2;
                SELECT s.SaleId FROM dbo.Sales s WHERE s.BatchSeq > 500;
            END;
            """,
            _databaseName);

        var connectionString = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var (modules, _) = await new LiveModuleReader(connectionString).ReadAsync();
        var parsedModules = modules.Select(m => SqlScriptParser.ParseText(m.QualifiedName, m.Definition)).ToList();

        var empirical = await EmpiricalWorkloadProbeCollector.CollectAsync(connectionString, parsedModules, catalog);

        Assert.NotNull(empirical.JoinRowOverrides);
        var custJoinKey = EmpiricalCardinalityContext.JoinKey("dbo.Sales", "CustomerId", "dbo.Customers", "CustomerId");
        var prodJoinKey = EmpiricalCardinalityContext.JoinKey("dbo.Sales", "ProductId", "dbo.Products", "ProductId");
        Assert.True(empirical.JoinRowOverrides!.ContainsKey(custJoinKey));
        Assert.True(empirical.JoinRowOverrides!.ContainsKey(prodJoinKey));
        Assert.NotEqual(empirical.JoinRowOverrides[custJoinKey], empirical.JoinRowOverrides[prodJoinKey]);

        Assert.NotNull(empirical.FilterSelectivityOverrides);
        var rcKey = EmpiricalCardinalityContext.FilterKey("dbo.Sales", ["RegionCode", "ChannelCode"]);
        var rsKey = EmpiricalCardinalityContext.FilterKey("dbo.Sales", ["RegionCode", "SegmentCode"]);
        Assert.True(empirical.FilterSelectivityOverrides!.ContainsKey(rcKey));
        Assert.True(empirical.FilterSelectivityOverrides!.ContainsKey(rsKey));
        Assert.NotEqual(empirical.FilterSelectivityOverrides[rcKey], empirical.FilterSelectivityOverrides[rsKey]);

        Assert.NotNull(empirical.AscendingKeyRowOverrides);
        var ascKey = EmpiricalCardinalityContext.AscendingKey("dbo.Sales", "BatchSeq");
        Assert.True(empirical.AscendingKeyRowOverrides!.ContainsKey(ascKey));
        Assert.Equal(100.0, empirical.AscendingKeyRowOverrides[ascKey]);

        var singleRegionStmt = ParseSelect("SELECT s.SaleId FROM dbo.Sales s WHERE s.RegionCode = 2;");
        var planRegion = CascadesEngine.Optimize(singleRegionStmt, catalog, CardinalityModelOptions.New(160), CostModelContext.Serial()).Plan!;
        var recostedRegion = PlanRegressionAnalyzer.RecostPlan(planRegion, empirical, CostModelContext.Serial());
        Assert.InRange(recostedRegion.EstimatedRows, 115.0, 125.0);

        var scaled10 = PlanRegressionAnalyzer.AnalyzeStatement(
            ParseSelect("SELECT s.SaleId FROM dbo.Sales s INNER JOIN dbo.Customers c ON s.CustomerId = c.CustomerId;"),
            catalog,
            new PlanRegressionRequest("probe.sql", CardinalityModelOptions.Legacy(110), CardinalityModelOptions.New(160), empirical, ScaleFactor: 10.0));
        var scaled1 = PlanRegressionAnalyzer.AnalyzeStatement(
            ParseSelect("SELECT s.SaleId FROM dbo.Sales s INNER JOIN dbo.Customers c ON s.CustomerId = c.CustomerId;"),
            catalog,
            new PlanRegressionRequest("probe.sql", CardinalityModelOptions.Legacy(110), CardinalityModelOptions.New(160), empirical, ScaleFactor: 1.0));
        Assert.Equal(10.0, scaled10.ScaleFactor);
        Assert.True(scaled10.NewTrueCost > scaled1.NewTrueCost * 2.0);
    }

    [Fact]
    public async Task FilteredIndexAndOrIndexUnion_MatchSqlServer2025Showplan()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.Tickets (
                TicketId INT NOT NULL PRIMARY KEY CLUSTERED,
                Status INT NOT NULL,
                Priority INT NOT NULL,
                ColA INT NOT NULL,
                ColB INT NOT NULL,
                Title CHAR(800) NOT NULL DEFAULT ('t')
            );
            GO
            CREATE NONCLUSTERED INDEX IX_Tickets_Open ON dbo.Tickets (Priority) INCLUDE (Title) WHERE Status = 1;
            CREATE NONCLUSTERED INDEX IX_Tickets_ColA ON dbo.Tickets (ColA);
            CREATE NONCLUSTERED INDEX IX_Tickets_ColB ON dbo.Tickets (ColB);
            GO
            WITH N AS (
                SELECT TOP (15000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT INTO dbo.Tickets (TicketId, Status, Priority, ColA, ColB)
            SELECT n,
                   CASE WHEN n <= 200 THEN 1 ELSE 2 END,
                   ((n - 1) % 50) + 1,
                   n,
                   n * 2
            FROM N;
            GO
            UPDATE STATISTICS dbo.Tickets WITH FULLSCAN;
            """,
            _databaseName);

        var connectionString = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var ceOpts150 = CardinalityModelOptions.New(150);
        var ceOpts160 = CardinalityModelOptions.New(160);
        var costCtx = CostModelContext.From(catalog, statementMaxDop: 1);

        var filteredLitSql = "SELECT TicketId, Title FROM dbo.Tickets WHERE Status = 1 AND Priority = 3 OPTION (MAXDOP 1);";
        var filteredLitPlan = CascadesEngine.Optimize(ParseSelect(filteredLitSql), catalog, ceOpts160, costCtx);
        var serverLitIndex = await GetFirstSeekOrScanIndexAsync(connectionString, filteredLitSql);
        Assert.Equal("IX_Tickets_Open", serverLitIndex);
        Assert.Contains("IX_Tickets_Open", filteredLitPlan.Plan!.Signature(), StringComparison.Ordinal);

        var filteredParamSql = "DECLARE @s INT = 1; SELECT TicketId, Title FROM dbo.Tickets WHERE Status = @s AND Priority = 3 OPTION (MAXDOP 1);";
        var filteredParamPlan = CascadesEngine.Optimize(ParseSelectFromBatch(filteredParamSql, 1), catalog, ceOpts160, costCtx);
        var serverParamIndex = await GetFirstSeekOrScanIndexAsync(connectionString, filteredParamSql);
        Assert.NotEqual("IX_Tickets_Open", serverParamIndex);
        Assert.DoesNotContain("IX_Tickets_Open", filteredParamPlan.Plan!.Signature(), StringComparison.Ordinal);

        var orUnionSql = "SELECT TicketId FROM dbo.Tickets WHERE ColA = 1 OR ColB = 2 OPTION (MAXDOP 1);";
        var orUnionPlan = CascadesEngine.Optimize(ParseSelect(orUnionSql), catalog, ceOpts160, costCtx);
        var hasUnionOp = await HasPhysicalOpAsync(connectionString, orUnionSql, "Concatenation", "Merge Join");
        Assert.True(hasUnionOp);
        Assert.Contains("Concatenation", orUnionPlan.Plan!.Signature(), StringComparison.Ordinal);
        Assert.Contains(orUnionPlan.Plan!.Kind, new[] { PhysicalOperatorKind.StreamAggregate, PhysicalOperatorKind.Sort });

        var arms = string.Join(" OR ", Enumerable.Range(1, 65).Select(i => i % 2 == 1 ? $"ColA = {i}" : $"ColB = {i * 2}"));
        var or65Sql = $"SELECT TicketId FROM dbo.Tickets WHERE {arms} OPTION (MAXDOP 1);";
        var or65At150 = CascadesEngine.Optimize(ParseSelect(or65Sql), catalog, ceOpts150, costCtx);
        var or65At160 = CascadesEngine.Optimize(ParseSelect(or65Sql), catalog, ceOpts160, costCtx);
        Assert.DoesNotContain("Concatenation", or65At150.Plan!.Signature(), StringComparison.Ordinal);
        Assert.Contains("Concatenation", or65At160.Plan!.Signature(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ReversedOnPredicate_AndNullRejectingOuterJoin_MatchSqlServer2025()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.Parents (
                ParentId INT NOT NULL PRIMARY KEY CLUSTERED,
                Code INT NOT NULL
            );
            GO
            CREATE TABLE dbo.Children (
                ChildId INT NOT NULL PRIMARY KEY CLUSTERED,
                ParentCode INT NOT NULL,
                Status INT NOT NULL,
                Payload CHAR(200) NOT NULL DEFAULT ('x')
            );
            GO
            CREATE NONCLUSTERED INDEX IX_Children_ParentCode ON dbo.Children (ParentCode);
            CREATE NONCLUSTERED INDEX IX_Children_Status ON dbo.Children (Status);
            GO
            WITH P AS (
                SELECT TOP (50) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects
            )
            INSERT INTO dbo.Parents (ParentId, Code)
            SELECT n, n FROM P;
            GO
            WITH C AS (
                SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT INTO dbo.Children (ChildId, ParentCode, Status)
            SELECT n, ((n - 1) % 50) + 1, CASE WHEN n <= 5 THEN 99 ELSE ((n - 1) % 5) + 1 END
            FROM C;
            GO
            CREATE STATISTICS ST_Parents_Code ON dbo.Parents (Code) WITH FULLSCAN;
            UPDATE STATISTICS dbo.Parents WITH FULLSCAN;
            UPDATE STATISTICS dbo.Children WITH FULLSCAN;
            """,
            _databaseName);

        var connectionString = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var ceOpts = CardinalityModelOptions.New(160);
        var costCtx = CostModelContext.From(catalog, statementMaxDop: 1);

        var reversedJoinSql = "SELECT p.ParentId, c.ChildId FROM dbo.Parents p INNER JOIN dbo.Children c ON c.ParentCode = p.Code WHERE p.ParentId = 1 OPTION (MAXDOP 1);";
        var reversedPlan = CascadesEngine.Optimize(ParseSelect(reversedJoinSql), catalog, ceOpts, costCtx);
        var serverHasSeek = await HasPhysicalOpAsync(connectionString, reversedJoinSql, "Index Seek");
        Assert.True(serverHasSeek);
        Assert.Contains("Index Seek (IX_Children_ParentCode)", reversedPlan.Plan!.Signature(), StringComparison.Ordinal);

        var outerNullRejectSql = "SELECT p.ParentId, c.ChildId FROM dbo.Parents p LEFT OUTER JOIN dbo.Children c ON p.Code = c.ParentCode WHERE c.Status = 99 OPTION (MAXDOP 1);";
        var outerNullRejectPlan = CascadesEngine.Optimize(ParseSelect(outerNullRejectSql), catalog, ceOpts, costCtx);
        var serverOuterHasSeek = await HasPhysicalOpAsync(connectionString, outerNullRejectSql, "Index Seek");
        Assert.True(serverOuterHasSeek);
        Assert.Contains("Index Seek (IX_Children_Status)", outerNullRejectPlan.Plan!.Signature(), StringComparison.Ordinal);

        var crossApplySql = "SELECT p.ParentId, c.ChildId FROM dbo.Parents p CROSS APPLY (SELECT TOP (1) c2.ChildId FROM dbo.Children c2 WHERE c2.ParentCode = p.Code) c WHERE p.ParentId = 1 OPTION (MAXDOP 1);";
        var crossApplyPlan = CascadesEngine.Optimize(ParseSelect(crossApplySql), catalog, ceOpts, costCtx);
        var serverApplyHasNl = await HasPhysicalOpAsync(connectionString, crossApplySql, "Nested Loops");
        Assert.True(serverApplyHasNl);
        Assert.False(crossApplyPlan.IsUnmodeled);
        Assert.Equal(PhysicalOperatorKind.NestedLoopsJoin, crossApplyPlan.Plan!.Kind);

        var unionDistinctSql = "SELECT Code FROM dbo.Parents UNION SELECT ParentCode FROM dbo.Children OPTION (MAXDOP 1);";
        var unionDistinctPlan = CascadesEngine.Optimize(ParseSelect(unionDistinctSql), catalog, ceOpts, costCtx);
        var serverUnionHasConcat = await HasPhysicalOpAsync(connectionString, unionDistinctSql, "Concatenation", "Merge Join");
        Assert.True(serverUnionHasConcat);
        Assert.False(unionDistinctPlan.IsUnmodeled);
        Assert.NotNull(unionDistinctPlan.Plan);
    }

    [Fact]
    public async Task BatchModeOnRowstore_AndForceOrder_MatchSqlServer2025()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.BigFact (
                FactId INT NOT NULL PRIMARY KEY CLUSTERED,
                Grp INT NOT NULL,
                Val INT NOT NULL
            );
            GO
            WITH N AS (
                SELECT TOP (150000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT INTO dbo.BigFact (FactId, Grp, Val)
            SELECT n, ((n - 1) % 100) + 1, n % 1000 FROM N;
            GO
            UPDATE STATISTICS dbo.BigFact WITH FULLSCAN;
            """,
            _databaseName);

        var connectionString = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();

        var bmorSql = "SELECT Grp, SUM(Val) FROM dbo.BigFact GROUP BY Grp OPTION (MAXDOP 4);";
        var hasBatchAt140 = await HasBatchModeAtCompatAsync(connectionString, bmorSql, 140);
        var hasBatchAt150 = await HasBatchModeAtCompatAsync(connectionString, bmorSql, 150);
        Assert.False(hasBatchAt140);
        Assert.True(hasBatchAt150);

        var migration = PlanRegressionAnalyzer.AnalyzeStatement(
            ParseSelect(bmorSql),
            catalog,
            new PlanRegressionRequest(
                "bmor-oracle.sql",
                CardinalityModelOptions.New(140),
                CardinalityModelOptions.New(150)));
        Assert.Equal(PlanMigrationVerdict.Improved, migration.Verdict);
    }

    private static async Task<bool> HasBatchModeAtCompatAsync(string connectionString, string sql, int compatLevel)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using (var compatCmd = connection.CreateCommand())
        {
            compatCmd.CommandText = $"ALTER DATABASE [{connection.Database}] SET COMPATIBILITY_LEVEL = {compatLevel};";
            await compatCmd.ExecuteNonQueryAsync();
        }

        await using (var onCmd = connection.CreateCommand())
        {
            onCmd.CommandText = "SET SHOWPLAN_XML ON;";
            await onCmd.ExecuteNonQueryAsync();
        }

        try
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            var xmlText = (string)(await cmd.ExecuteScalarAsync())!;
            var doc = XDocument.Parse(xmlText);
            XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
            return doc.Descendants(ns + "RelOp")
                .Any(e => string.Equals(e.Attribute("EstimatedExecutionMode")?.Value, "Batch", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            await using var offCmd = connection.CreateCommand();
            offCmd.CommandText = "SET SHOWPLAN_XML OFF;";
            await offCmd.ExecuteNonQueryAsync();
        }
    }

    private static Microsoft.SqlServer.TransactSql.ScriptDom.SelectStatement ParseSelectFromBatch(string sql, int statementIndex)
    {
        var parsed = SqlScriptParser.ParseText("oracle.sql", sql);
        Assert.False(parsed.HasErrors);
        return Assert.IsType<Microsoft.SqlServer.TransactSql.ScriptDom.SelectStatement>(
            ((Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript)parsed.Fragment!).Batches[0].Statements[statementIndex]);
    }

    private static async Task<bool> HasPhysicalOpAsync(string connectionString, string sql, params string[] ops)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using (var onCmd = connection.CreateCommand())
        {
            onCmd.CommandText = "SET SHOWPLAN_XML ON;";
            await onCmd.ExecuteNonQueryAsync();
        }

        try
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            var xmlText = (string)(await cmd.ExecuteScalarAsync())!;
            var doc = XDocument.Parse(xmlText);
            XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
            return doc.Descendants(ns + "RelOp")
                .Any(e => e.Attribute("PhysicalOp")?.Value is { } op && ops.Contains(op, StringComparer.Ordinal));
        }
        finally
        {
            await using var offCmd = connection.CreateCommand();
            offCmd.CommandText = "SET SHOWPLAN_XML OFF;";
            await offCmd.ExecuteNonQueryAsync();
        }
    }

    private static async Task<string?> GetFirstSeekOrScanIndexAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using (var onCmd = connection.CreateCommand())
        {
            onCmd.CommandText = "SET SHOWPLAN_XML ON;";
            await onCmd.ExecuteNonQueryAsync();
        }

        try
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            var xmlText = (string)(await cmd.ExecuteScalarAsync())!;
            var doc = XDocument.Parse(xmlText);
            XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
            var obj = doc.Descendants(ns + "IndexScan")
                .Elements(ns + "Object")
                .FirstOrDefault(o => o.Attribute("Index") is not null);
            return obj?.Attribute("Index")?.Value.Trim('[', ']');
        }
        finally
        {
            await using var offCmd = connection.CreateCommand();
            offCmd.CommandText = "SET SHOWPLAN_XML OFF;";
            await offCmd.ExecuteNonQueryAsync();
        }
    }

    private static Microsoft.SqlServer.TransactSql.ScriptDom.SelectStatement ParseSelect(string sql)
    {
        var parsed = SqlScriptParser.ParseText("oracle.sql", sql);
        Assert.False(parsed.HasErrors);
        return Assert.IsType<Microsoft.SqlServer.TransactSql.ScriptDom.SelectStatement>(
            ((Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript)parsed.Fragment!).Batches[0].Statements[0]);
    }

    private static async Task<string> GetRootPhysicalOpAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();

        await using (var onCmd = connection.CreateCommand())
        {
            onCmd.CommandText = "SET SHOWPLAN_XML ON;";
            await onCmd.ExecuteNonQueryAsync();
        }

        try
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            var xmlText = (string)(await cmd.ExecuteScalarAsync())!;
            var doc = XDocument.Parse(xmlText);
            XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
            var rootRelOp = doc.Descendants(ns + "QueryPlan").First().Elements(ns + "RelOp").First();
            return rootRelOp.Attribute("PhysicalOp")!.Value;
        }
        finally
        {
            await using var offCmd = connection.CreateCommand();
            offCmd.CommandText = "SET SHOWPLAN_XML OFF;";
            await offCmd.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task CompositeIndexSeek_EqualityOrderEliminatesSort_AndUncoveredResidualFlipsToScan()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.SeekItems (
                Id INT NOT NULL PRIMARY KEY CLUSTERED,
                Cat INT NOT NULL,
                SubCat INT NOT NULL,
                UnindexedFlag INT NOT NULL,
                Payload CHAR(200) NOT NULL DEFAULT ('x')
            );
            GO
            CREATE NONCLUSTERED INDEX IX_SeekItems_CatSub ON dbo.SeekItems (Cat, SubCat);
            GO
            WITH N AS (
                SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT INTO dbo.SeekItems (Id, Cat, SubCat, UnindexedFlag)
            SELECT n,
                   CASE WHEN n <= 10 THEN 1 ELSE ((n - 1) % 9) + 2 END,
                   n % 100,
                   CASE WHEN n = 5000 THEN 1 ELSE 2 END
            FROM N;
            GO
            UPDATE STATISTICS dbo.SeekItems WITH FULLSCAN;
            CREATE STATISTICS ST_SeekItems_UnindexedFlag ON dbo.SeekItems (UnindexedFlag) WITH FULLSCAN;
            """,
            _databaseName);

        var connectionString = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var ceOpts = CardinalityModelOptions.New(160);
        var costCtx = CostModelContext.From(catalog, statementMaxDop: 1);

        var orderSql = "SELECT Id, Cat, SubCat FROM dbo.SeekItems WHERE Cat = 1 ORDER BY SubCat OPTION (MAXDOP 1);";
        var orderPlan = CascadesEngine.Optimize(ParseSelect(orderSql), catalog, ceOpts, costCtx);
        var serverOrderHasSort = await HasPhysicalOpAsync(connectionString, orderSql, "Sort");
        Assert.False(serverOrderHasSort);
        Assert.DoesNotContain("Sort", orderPlan.Plan!.Signature(), StringComparison.Ordinal);
        Assert.Contains("Index Seek", orderPlan.Plan!.Signature(), StringComparison.Ordinal);

        var residualSql = "SELECT Id, Payload FROM dbo.SeekItems WHERE Cat <= 8 AND UnindexedFlag = 1 OPTION (MAXDOP 1);";
        var residualPlan = CascadesEngine.Optimize(ParseSelect(residualSql), catalog, ceOpts, costCtx);
        var serverResidualOp = await GetRootPhysicalOpAsync(connectionString, residualSql);
        Assert.Equal("Clustered Index Scan", serverResidualOp);
        Assert.Equal(PhysicalOperatorKind.ClusteredIndexScan, residualPlan.Plan!.Kind);
    }

    [Fact]
    public async Task ParallelHashJoin_IncludesRepartitionOrDistributeExchange_MatchingSqlServerShowplan()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.ParLeft (Id INT NOT NULL PRIMARY KEY CLUSTERED, JoinKey INT NOT NULL, Pad CHAR(200) NOT NULL DEFAULT ('x'));
            GO
            CREATE TABLE dbo.ParRight (Id INT NOT NULL PRIMARY KEY CLUSTERED, JoinKey INT NOT NULL, Pad CHAR(200) NOT NULL DEFAULT ('y'));
            GO
            WITH N AS (
                SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT INTO dbo.ParLeft (Id, JoinKey) SELECT n, n % 500 FROM N;
            GO
            WITH N AS (
                SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT INTO dbo.ParRight (Id, JoinKey) SELECT n, n % 500 FROM N;
            GO
            UPDATE STATISTICS dbo.ParLeft WITH FULLSCAN;
            UPDATE STATISTICS dbo.ParRight WITH FULLSCAN;
            """,
            _databaseName);

        var connectionString = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var ceOpts = CardinalityModelOptions.New(160);
        var costCtx = CostModelContext.From(catalog, statementMaxDop: 4) with { CostThresholdForParallelism = 1 };

        var sql = "SELECT l.Id, r.Id FROM dbo.ParLeft l INNER JOIN dbo.ParRight r ON l.JoinKey = r.JoinKey OPTION (HASH JOIN, MAXDOP 4, USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE'));";
        var serverHasParallelism = await HasPhysicalOpAsync(connectionString, sql, "Parallelism");
        var ourPlan = CascadesEngine.Optimize(ParseSelect(sql), catalog, ceOpts, costCtx);

        Assert.True(serverHasParallelism);
        Assert.NotNull(ourPlan.Plan);
        Assert.Contains("Repartition Streams", ourPlan.Plan!.Signature(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Lowering_RequiredColumnsAndSynonymAndExcept_MatchSqlServer2025()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.WideOrders (
                Id INT NOT NULL PRIMARY KEY CLUSTERED,
                Cat INT NOT NULL,
                Payload CHAR(200) NOT NULL DEFAULT ('x')
            );
            GO
            CREATE NONCLUSTERED INDEX IX_WideOrders_Cat ON dbo.WideOrders (Cat);
            GO
            CREATE SYNONYM dbo.WideOrdersSyn FOR dbo.WideOrders;
            GO
            WITH N AS (
                SELECT TOP (5000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT INTO dbo.WideOrders (Id, Cat)
            SELECT n, ((n - 1) % 10) + 1 FROM N;
            GO
            UPDATE STATISTICS dbo.WideOrders WITH FULLSCAN;
            """,
            _databaseName);

        var connectionString = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var ceOpts = CardinalityModelOptions.New(160);
        var costCtx = CostModelContext.From(catalog, statementMaxDop: 1);

        var wideSql = "SELECT Id, Payload FROM dbo.WideOrders WHERE Cat = 1 OPTION (MAXDOP 1);";
        var serverRoot = await GetRootPhysicalOpAsync(connectionString, wideSql);
        var ourWidePlan = CascadesEngine.Optimize(ParseSelect(wideSql), catalog, ceOpts, costCtx);
        Assert.Equal("Clustered Index Scan", serverRoot);
        Assert.Equal(PhysicalOperatorKind.ClusteredIndexScan, ourWidePlan.Plan!.Kind);

        var synPlan = CascadesEngine.Optimize(
            ParseSelect("SELECT Id FROM dbo.WideOrdersSyn WHERE Cat = 1 OPTION (MAXDOP 1);"),
            catalog, ceOpts, costCtx);
        Assert.False(synPlan.IsUnmodeled);

        var exceptPlan = CascadesEngine.Optimize(
            ParseSelect("SELECT Id FROM dbo.WideOrders WHERE Cat = 1 EXCEPT SELECT Id FROM dbo.WideOrders WHERE Cat = 2;"),
            catalog, ceOpts, costCtx);
        Assert.False(exceptPlan.IsUnmodeled);

        var winSql = "SELECT Id, ROW_NUMBER() OVER (PARTITION BY Cat ORDER BY Id) AS rn FROM dbo.WideOrders WHERE Cat = 1 OPTION (MAXDOP 1);";
        var winPlan = CascadesEngine.Optimize(ParseSelect(winSql), catalog, ceOpts, costCtx);
        Assert.False(winPlan.IsUnmodeled);
        Assert.True(await HasPhysicalOpAsync(connectionString, winSql, "Index Seek", "Clustered Index Scan"));

        var grpExprSql = "SELECT Cat + 0 AS g, COUNT(*) AS cnt FROM dbo.WideOrders GROUP BY Cat + 0 OPTION (MAXDOP 1);";
        var grpExprPlan = CascadesEngine.Optimize(ParseSelect(grpExprSql), catalog, ceOpts, costCtx);
        Assert.False(grpExprPlan.IsUnmodeled);
        Assert.True(await HasPhysicalOpAsync(connectionString, grpExprSql, "Hash Match", "Stream Aggregate"));

        var topSortSql = "SELECT TOP (5) Id, Payload FROM dbo.WideOrders ORDER BY Payload;";
        var topSortPlan = CascadesEngine.Optimize(ParseSelect(topSortSql), catalog, ceOpts, CostModelContext.From(catalog, statementMaxDop: 1));
        Assert.True(await HasPhysicalOpAsync(connectionString, topSortSql, "Sort"));
        Assert.False(topSortPlan.Plan!.IsParallel);
    }

    [Fact]
    public async Task Batch2_DistinctFrom_OpenJson_StringSplit_AndDisabledRowGoal_MatchSqlServer2025()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 160;
            GO
            CREATE TABLE dbo.B2Orders (Id INT NOT NULL PRIMARY KEY CLUSTERED, Cat INT NULL);
            GO
            INSERT INTO dbo.B2Orders (Id, Cat) VALUES (1, 1), (2, NULL);
            """,
            _databaseName);

        var connectionString = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        Assert.False(catalog.IsScopedConfigurationDisabled("DISABLE_OPTIMIZER_ROWGOAL"));

        var ceOpts = CardinalityModelOptions.New(160);
        var costCtx = CostModelContext.From(catalog, statementMaxDop: 1);

        var splitPlan = CascadesEngine.Optimize(
            ParseSelect("SELECT s.[value] FROM STRING_SPLIT(N'a,b', N',') s;"),
            catalog, ceOpts, costCtx);
        Assert.False(splitPlan.IsUnmodeled);

        var openJsonPlan = CascadesEngine.Optimize(
            ParseSelect("SELECT j.[value] FROM OPENJSON(N'[1,2]') j;"),
            catalog, ceOpts, costCtx);
        Assert.False(openJsonPlan.IsUnmodeled);
    }

    [Fact]
    public async Task Commit1_LeftAntiSemiHashProbeDoesNotApplyRowGoal_AndMatchesSqlServer2025()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 170;
            GO
            CREATE TABLE dbo.LoProbeA (Id INT NOT NULL PRIMARY KEY CLUSTERED, Pad CHAR(100) NOT NULL DEFAULT ('a'));
            CREATE TABLE dbo.LoProbeB (Id INT NOT NULL PRIMARY KEY CLUSTERED, Pad CHAR(100) NOT NULL DEFAULT ('b'));
            GO
            WITH N AS (
                SELECT TOP (500) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT INTO dbo.LoProbeA (Id) SELECT n FROM N;
            WITH N AS (
                SELECT TOP (5000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT INTO dbo.LoProbeB (Id) SELECT n FROM N;
            GO
            UPDATE STATISTICS dbo.LoProbeA WITH FULLSCAN;
            UPDATE STATISTICS dbo.LoProbeB WITH FULLSCAN;
            """,
            _databaseName);

        var connectionString = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var ceOpts = CardinalityModelOptions.New(170);
        var costCtx = CostModelContext.From(catalog, statementMaxDop: 1);

        var leftAntiSql = "SELECT TOP (1) a.Id FROM dbo.LoProbeA a WHERE NOT EXISTS (SELECT 1 FROM dbo.LoProbeB b WHERE b.Id = a.Id) OPTION (HASH JOIN, FORCE ORDER, MAXDOP 1);";
        var rightOuterSql = "SELECT TOP (1) a.Id, b.Pad FROM dbo.LoProbeA a RIGHT OUTER JOIN dbo.LoProbeB b ON a.Id = b.Id OPTION (HASH JOIN, FORCE ORDER, MAXDOP 1);";

        var serverLeftAntiProbeRows = await GetHashProbeEstimatedRowsAsync(connectionString, leftAntiSql);
        var serverRightOuterProbeRows = await GetHashProbeEstimatedRowsAsync(connectionString, rightOuterSql);
        Assert.True(serverLeftAntiProbeRows >= 4500.0);
        Assert.True(serverRightOuterProbeRows < serverLeftAntiProbeRows * 0.5);

        var ourLeftAnti = CascadesEngine.Optimize(ParseSelect(leftAntiSql), catalog, ceOpts, costCtx);
        var ourRightOuter = CascadesEngine.Optimize(ParseSelect(rightOuterSql), catalog, ceOpts, costCtx);
        var laHash = FindNodeByKind(ourLeftAnti.Plan!, PhysicalOperatorKind.HashJoin);
        var roHash = FindNodeByKind(ourRightOuter.Plan!, PhysicalOperatorKind.HashJoin);
        Assert.NotNull(laHash);
        Assert.NotNull(roHash);
        Assert.True(laHash!.Children[1].Cost.SubtreeCost > roHash!.Children[1].Cost.SubtreeCost * 5.0);
    }

    [Fact]
    public async Task Commit2_SingleTableRowstoreSortDoesNotUseBatchMode_AndMatchesSqlServer2025()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 160;
            GO
            CREATE TABLE dbo.SortBmorT (Id INT NOT NULL PRIMARY KEY CLUSTERED, Val INT NOT NULL, Pad CHAR(200) NOT NULL DEFAULT ('x'));
            GO
            WITH N AS (
                SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT INTO dbo.SortBmorT (Id, Val) SELECT n, (n * 37) % 10000 FROM N;
            GO
            UPDATE STATISTICS dbo.SortBmorT WITH FULLSCAN;
            """,
            _databaseName);

        var connectionString = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var ceOpts = CardinalityModelOptions.New(160);
        var costCtx = CostModelContext.From(catalog, statementMaxDop: 1);

        var sortSql = "SELECT Id, Val, Pad FROM dbo.SortBmorT ORDER BY Val OPTION (MAXDOP 1);";
        var serverSortBatchMode = await GetSortExecutionModeAsync(connectionString, sortSql);
        Assert.Equal("Row", serverSortBatchMode);

        var ourSort = CascadesEngine.Optimize(ParseSelect(sortSql), catalog, ceOpts, costCtx);
        var sortNode = ourSort.Plan!.Kind == PhysicalOperatorKind.Sort
            ? ourSort.Plan
            : ourSort.Plan.Children.FirstOrDefault(c => c.Kind == PhysicalOperatorKind.Sort);
        Assert.NotNull(sortNode);
        Assert.False(sortNode!.IsBatchMode);
    }

    [Fact]
    public async Task Commit4_CteJoin_AndCrossApply_ChooseNonCartesianJoinPlansMatchingSqlServer2025()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 160;
            GO
            CREATE TABLE dbo.C4Parent (Id INT NOT NULL PRIMARY KEY CLUSTERED, Cat INT NOT NULL);
            CREATE TABLE dbo.C4Child (Id INT NOT NULL PRIMARY KEY CLUSTERED, ParentId INT NOT NULL, Val INT NOT NULL);
            CREATE NONCLUSTERED INDEX IX_C4Child_ParentId ON dbo.C4Child (ParentId) INCLUDE (Val);
            GO
            WITH N AS (
                SELECT TOP (500) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT INTO dbo.C4Parent (Id, Cat) SELECT n, n % 10 FROM N;
            WITH N AS (
                SELECT TOP (5000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT INTO dbo.C4Child (Id, ParentId, Val) SELECT n, ((n - 1) % 500) + 1, n FROM N;
            GO
            UPDATE STATISTICS dbo.C4Parent WITH FULLSCAN;
            UPDATE STATISTICS dbo.C4Child WITH FULLSCAN;
            """,
            _databaseName);

        var connectionString = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var ceOpts = CardinalityModelOptions.New(160);
        var costCtx = CostModelContext.From(catalog, statementMaxDop: 1);

        var cteSql = "WITH P AS (SELECT Id FROM dbo.C4Parent WHERE Cat = 1), C AS (SELECT ParentId, Val FROM dbo.C4Child) SELECT p.Id, c.Val FROM P p INNER JOIN C c ON p.Id = c.ParentId OPTION (MAXDOP 1);";
        Assert.True(await HasPhysicalOpAsync(connectionString, cteSql, "Nested Loops", "Hash Match", "Merge Join"));
        var ourCte = CascadesEngine.Optimize(ParseSelect(cteSql), catalog, ceOpts, costCtx);
        Assert.False(ourCte.IsUnmodeled);
        Assert.True(ourCte.Plan!.EstimatedRows < 10_000.0);

        var applySql = "SELECT p.Id, x.Val FROM dbo.C4Parent p CROSS APPLY (SELECT c.Val FROM dbo.C4Child c WHERE c.ParentId = p.Id) x WHERE p.Cat = 1 OPTION (MAXDOP 1);";
        Assert.True(await HasPhysicalOpAsync(connectionString, applySql, "Nested Loops", "Hash Match", "Merge Join"));
        var ourApply = CascadesEngine.Optimize(ParseSelect(applySql), catalog, ceOpts, costCtx);
        Assert.False(ourApply.IsUnmodeled);
        Assert.True(ourApply.Plan!.EstimatedRows < 10_000.0);
    }

    private static async Task<string> GetSortExecutionModeAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using (var onCmd = connection.CreateCommand())
        {
            onCmd.CommandText = "SET SHOWPLAN_XML ON;";
            await onCmd.ExecuteNonQueryAsync();
        }

        try
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            var xmlText = (string)(await cmd.ExecuteScalarAsync())!;
            var doc = XDocument.Parse(xmlText);
            XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
            var sortRelOp = doc.Descendants(ns + "RelOp")
                .First(e => e.Attribute("PhysicalOp")?.Value == "Sort");
            return sortRelOp.Attribute("EstimatedExecutionMode")?.Value ?? "Row";
        }
        finally
        {
            await using var offCmd = connection.CreateCommand();
            offCmd.CommandText = "SET SHOWPLAN_XML OFF;";
            await offCmd.ExecuteNonQueryAsync();
        }
    }

    private static async Task<double> GetHashProbeEstimatedRowsAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using (var onCmd = connection.CreateCommand())
        {
            onCmd.CommandText = "SET SHOWPLAN_XML ON;";
            await onCmd.ExecuteNonQueryAsync();
        }

        try
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            var xmlText = (string)(await cmd.ExecuteScalarAsync())!;
            var doc = XDocument.Parse(xmlText);
            XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
            var hashRelOp = doc.Descendants(ns + "RelOp")
                .First(e => e.Attribute("PhysicalOp")?.Value == "Hash Match");
            var probeRelOp = hashRelOp.Element(ns + "Hash")!.Elements(ns + "RelOp").ElementAt(1);
            return double.Parse(probeRelOp.Attribute("EstimateRows")!.Value, System.Globalization.CultureInfo.InvariantCulture);
        }
        finally
        {
            await using var offCmd = connection.CreateCommand();
            offCmd.CommandText = "SET SHOWPLAN_XML OFF;";
            await offCmd.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task Pass4Optimizer_FullOuterMergeOrderPermutedStreamAggAndCompositeInSeek_MatchSqlServer2025()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.P4OracleA (Id INT NOT NULL PRIMARY KEY CLUSTERED, K INT NOT NULL);
            CREATE TABLE dbo.P4OracleB (Id INT NOT NULL PRIMARY KEY CLUSTERED, K INT NOT NULL);
            CREATE TABLE dbo.P4OracleComp (A INT NOT NULL, B INT NOT NULL, V INT NOT NULL);
            CREATE CLUSTERED INDEX CX_P4OracleComp ON dbo.P4OracleComp (B, A);
            GO
            WITH N AS (SELECT TOP (500) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT INTO dbo.P4OracleA (Id, K) SELECT n, n FROM N;
            WITH N AS (SELECT TOP (500) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT INTO dbo.P4OracleB (Id, K) SELECT n, n FROM N;
            WITH N AS (SELECT TOP (5000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT INTO dbo.P4OracleComp (A, B, V) SELECT n % 50, n % 25, n FROM N;
            GO
            UPDATE STATISTICS dbo.P4OracleA WITH FULLSCAN;
            UPDATE STATISTICS dbo.P4OracleB WITH FULLSCAN;
            UPDATE STATISTICS dbo.P4OracleComp WITH FULLSCAN;
            """,
            _databaseName);

        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var ce = CardinalityModelOptions.New(160);
        var ctx = CostModelContext.Serial(160);

        const string permSql = "SELECT A, B, COUNT(*) AS Cnt FROM dbo.P4OracleComp GROUP BY A, B OPTION (ORDER GROUP);";
        Assert.True(await HasPhysicalOpAsync(connStr, permSql, "Stream Aggregate"));
        Assert.False(await HasPhysicalOpAsync(connStr, permSql, "Sort"));
        var permPlan = CascadesEngine.Optimize(ParseSelect(permSql), catalog, ce, ctx);
        Assert.Equal(PhysicalOperatorKind.StreamAggregate, permPlan.Plan!.Kind);
        Assert.DoesNotContain("Sort", permPlan.Plan.Signature(), StringComparison.Ordinal);

        const string compInSql = "SELECT A FROM dbo.P4OracleComp WHERE B IN (1, 2, 3) AND A = 42;";
        Assert.True(await HasPhysicalOpAsync(connStr, compInSql, "Clustered Index Seek"));
        var compInPlan = CascadesEngine.Optimize(ParseSelect(compInSql), catalog, ce, ctx);
        Assert.Contains("Clustered Index Seek", compInPlan.Plan!.Signature(), StringComparison.Ordinal);
        Assert.Null(compInPlan.Plan.Details.ResidualPredicate);
    }

    [Fact]
    public async Task Unit4a_OuterJoinNullRejectionAndDistinctFromConstraints_MatchSqlServer2025()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.U4Left (Id INT NOT NULL PRIMARY KEY CLUSTERED, K INT NOT NULL);
            CREATE TABLE dbo.U4Mid (Id INT NOT NULL PRIMARY KEY CLUSTERED, K2 INT NULL);
            CREATE TABLE dbo.U4Right (Id INT NOT NULL PRIMARY KEY CLUSTERED, Val INT NULL);
            GO
            INSERT INTO dbo.U4Left (Id, K) VALUES (1, 10), (2, 20), (3, 999);
            INSERT INTO dbo.U4Mid (Id, K2) VALUES (10, 100), (20, 999);
            INSERT INTO dbo.U4Right (Id, Val) VALUES (100, 1), (101, NULL);
            GO
            UPDATE STATISTICS dbo.U4Left WITH FULLSCAN;
            UPDATE STATISTICS dbo.U4Mid WITH FULLSCAN;
            UPDATE STATISTICS dbo.U4Right WITH FULLSCAN;
            """,
            _databaseName);

        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();

        const string notBetweenSql = "SELECT l.Id, r.Val FROM dbo.U4Left l LEFT JOIN dbo.U4Right r ON l.K = r.Id WHERE NOT (5 BETWEEN 10 AND r.Val);";
        Assert.Equal(3, await CountRowsAsync(connStr, notBetweenSql));
        Assert.True(await HasAnyLogicalOpAsync(connStr, notBetweenSql, "Left Outer Join", "Right Outer Join"));
        var notBetweenBound = SilentScan.Core.Optimizer.Algebrizer.SqlAlgebrizer.Bind(ParseSelect(notBetweenSql), catalog);
        var notBetweenNorm = SilentScan.Core.Optimizer.Algebrizer.QueryNormalizer.Normalize(notBetweenBound.Root, notBetweenBound.ColRefs, catalog);
        var notBetweenJoin = FindFirstJoin(notBetweenNorm);
        Assert.NotNull(notBetweenJoin);
        Assert.Equal(JoinKind.LeftOuter, notBetweenJoin!.Kind);

        const string nestedLojSql = "SELECT l.Id, r.Val FROM dbo.U4Left l LEFT JOIN (dbo.U4Mid m LEFT JOIN dbo.U4Right r ON m.K2 = r.Id) ON l.K = m.Id WHERE r.Val = 1;";
        Assert.Equal(1, await CountRowsAsync(connStr, nestedLojSql));
        Assert.False(await HasAnyLogicalOpAsync(connStr, nestedLojSql, "Left Outer Join", "Right Outer Join", "Full Outer Join"));
        var nestedBound = SilentScan.Core.Optimizer.Algebrizer.SqlAlgebrizer.Bind(ParseSelect(nestedLojSql), catalog);
        var nestedNorm = SilentScan.Core.Optimizer.Algebrizer.QueryNormalizer.Normalize(nestedBound.Root, nestedBound.ColRefs, catalog);
        Assert.All(CollectJoins(nestedNorm), j => Assert.Equal(JoinKind.Inner, j.Kind));

        const string caseKeepLojSql = "SELECT l.Id, r.Val FROM dbo.U4Left l LEFT JOIN dbo.U4Right r ON l.K = r.Id WHERE CASE WHEN r.Val = 1 THEN 1 ELSE 1 END = 1;";
        Assert.Equal(3, await CountRowsAsync(connStr, caseKeepLojSql));
        Assert.True(await HasAnyLogicalOpAsync(connStr, caseKeepLojSql, "Left Outer Join", "Right Outer Join"));
        var caseKeepBound = SilentScan.Core.Optimizer.Algebrizer.SqlAlgebrizer.Bind(ParseSelect(caseKeepLojSql), catalog);
        var caseKeepNorm = SilentScan.Core.Optimizer.Algebrizer.QueryNormalizer.Normalize(caseKeepBound.Root, caseKeepBound.ColRefs, catalog);
        Assert.Equal(JoinKind.LeftOuter, FindFirstJoin(caseKeepNorm)!.Kind);

        const string caseInnerSql = "SELECT l.Id, r.Val FROM dbo.U4Left l LEFT JOIN dbo.U4Right r ON l.K = r.Id WHERE CASE WHEN r.Val = 1 THEN 1 ELSE r.Val END = 1;";
        Assert.Equal(0, await CountRowsAsync(connStr, caseInnerSql));
        var caseInnerBound = SilentScan.Core.Optimizer.Algebrizer.SqlAlgebrizer.Bind(ParseSelect(caseInnerSql), catalog);
        var caseInnerNorm = SilentScan.Core.Optimizer.Algebrizer.QueryNormalizer.Normalize(caseInnerBound.Root, caseInnerBound.ColRefs, catalog);
        Assert.Equal(JoinKind.Inner, FindFirstJoin(caseInnerNorm)!.Kind);

        const string distinctSql = "SELECT r.Id FROM dbo.U4Right r WHERE r.Val IS DISTINCT FROM 5 AND r.Val IS NULL;";
        var distinctRows = await CountRowsAsync(connStr, distinctSql);
        Assert.Equal(1, distinctRows);
        var distinctBound = SilentScan.Core.Optimizer.Algebrizer.SqlAlgebrizer.Bind(ParseSelect(distinctSql), catalog);
        var distinctNorm = SilentScan.Core.Optimizer.Algebrizer.QueryNormalizer.Normalize(distinctBound.Root, distinctBound.ColRefs, catalog);
        Assert.IsNotType<SilentScan.Core.Optimizer.Ir.RelConstTableGet>(distinctNorm);

        const string notDistinctNullSql = "SELECT r.Id FROM dbo.U4Right r WHERE NOT (r.Val IS DISTINCT FROM NULL);";
        var notDistinctNullRows = await CountRowsAsync(connStr, notDistinctNullSql);
        Assert.Equal(1, notDistinctNullRows);
        var notDistinctBound = SilentScan.Core.Optimizer.Algebrizer.SqlAlgebrizer.Bind(ParseSelect(notDistinctNullSql), catalog);
        var notDistinctNorm = SilentScan.Core.Optimizer.Algebrizer.QueryNormalizer.Normalize(notDistinctBound.Root, notDistinctBound.ColRefs, catalog);
        Assert.IsNotType<SilentScan.Core.Optimizer.Ir.RelConstTableGet>(notDistinctNorm);
    }

    [Fact]
    public async Task Unit4b_HavingAggUnionAllAndLojResidualPushdown_MatchSqlServer2025()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.U4bOrders (Id INT NOT NULL PRIMARY KEY CLUSTERED, RegionCode INT NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');
            CREATE TABLE dbo.U4bArchive (Id INT NOT NULL PRIMARY KEY CLUSTERED, RegionCode INT NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');
            CREATE INDEX IX_U4bOrders_Reg ON dbo.U4bOrders (RegionCode);
            CREATE INDEX IX_U4bArchive_Reg ON dbo.U4bArchive (RegionCode);
            GO
            WITH N AS (SELECT TOP (500) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT INTO dbo.U4bOrders (Id, RegionCode) SELECT n, n % 50 FROM N;
            WITH N AS (SELECT TOP (500) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT INTO dbo.U4bArchive (Id, RegionCode) SELECT n + 1000, n % 50 FROM N;
            GO
            UPDATE STATISTICS dbo.U4bOrders WITH FULLSCAN;
            UPDATE STATISTICS dbo.U4bArchive WITH FULLSCAN;
            """,
            _databaseName);

        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var ce = CardinalityModelOptions.New(170);
        var ctx = CostModelContext.Serial(170);

        const string havingAggSql = "SELECT RegionCode, MAX(RegionCode) AS MaxR FROM dbo.U4bOrders GROUP BY RegionCode HAVING MAX(RegionCode) > 10 OPTION (MAXDOP 1);";
        Assert.True(await CountRowsAsync(connStr, havingAggSql) > 0);
        var boundHaving = SilentScan.Core.Optimizer.Algebrizer.SqlAlgebrizer.Bind(ParseSelect(havingAggSql), catalog);
        var normHaving = SilentScan.Core.Optimizer.Algebrizer.QueryNormalizer.Normalize(boundHaving.Root, boundHaving.ColRefs, catalog);
        var selAboveGb = FindSelects(normHaving).Single();
        Assert.IsType<SilentScan.Core.Optimizer.Ir.RelGroupBy>(selAboveGb.Child);

        const string unionSeekSql = """
            SELECT Id FROM (
                SELECT Id, RegionCode FROM dbo.U4bOrders
                UNION ALL
                SELECT Id, RegionCode FROM dbo.U4bArchive
            ) u
            WHERE u.RegionCode = 7
            OPTION (MAXDOP 1);
            """;
        Assert.Equal(20, await CountRowsAsync(connStr, unionSeekSql));
        Assert.True(await HasPhysicalOpAsync(connStr, unionSeekSql, "Index Seek"));
        var unionPlan = CascadesEngine.Optimize(ParseSelect(unionSeekSql), catalog, ce, ctx);
        Assert.Contains("Index Seek", unionPlan.Plan!.Signature(), StringComparison.Ordinal);

        const string lojResSeekSql = """
            SELECT o.Id, a.RegionCode
            FROM dbo.U4bOrders o
            LEFT JOIN dbo.U4bArchive a ON o.Id = a.Id AND a.RegionCode = 7
            WHERE o.Id <= 10
            OPTION (MAXDOP 1);
            """;
        Assert.Equal(10, await CountRowsAsync(connStr, lojResSeekSql));
        var lojResPlan = CascadesEngine.Optimize(ParseSelect(lojResSeekSql), catalog, ce, ctx);
        Assert.Equal(10.0, Math.Round(lojResPlan.Plan!.EstimatedRows), 1);
    }

    [Fact]
    public async Task Unit4c_GroupingSetsWindowTypesUnionDominantTypeAndUpdateTarget_MatchSqlServer2025()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.U4cInt (Id INT NOT NULL PRIMARY KEY CLUSTERED, V INT NOT NULL);
            CREATE TABLE dbo.U4cBig (Id BIGINT NOT NULL PRIMARY KEY CLUSTERED, V BIGINT NOT NULL);
            CREATE TABLE dbo.U4cOrd (Id INT NOT NULL PRIMARY KEY CLUSTERED, Cat INT NOT NULL);
            GO
            INSERT INTO dbo.U4cInt VALUES (1, 10);
            INSERT INTO dbo.U4cBig VALUES (2, 20);
            INSERT INTO dbo.U4cOrd VALUES (1, 1), (2, 1);
            GO
            """,
            _databaseName);

        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();

        await using var conn = new SqlConnection(connStr);
        await conn.OpenAsync();

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT V FROM dbo.U4cInt UNION ALL SELECT V FROM dbo.U4cBig;";
            await using var reader = await cmd.ExecuteReaderAsync(System.Data.CommandBehavior.SchemaOnly);
            var schema = await reader.GetColumnSchemaAsync();
            Assert.Equal("bigint", schema[0].DataTypeName);
        }

        var unionBound = SilentScan.Core.Optimizer.Algebrizer.SqlAlgebrizer.Bind(ParseSelect("SELECT V FROM dbo.U4cInt UNION ALL SELECT V FROM dbo.U4cBig;"), catalog);
        var unionNode = Assert.IsType<SilentScan.Core.Optimizer.Ir.RelUnionAll>(unionBound.Root);
        Assert.Equal(SilentScan.Core.TypeInference.SqlTypeCategory.BigInt, unionBound.ColRefs.Get(unionNode.ColumnMappings[0].OutputCol).Type?.Category);

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT SUM(V) OVER (PARTITION BY Id) FROM dbo.U4cInt;";
            await using var reader = await cmd.ExecuteReaderAsync(System.Data.CommandBehavior.SchemaOnly);
            var schema = await reader.GetColumnSchemaAsync();
            Assert.Equal("int", schema[0].DataTypeName);
        }

        var winBound = SilentScan.Core.Optimizer.Algebrizer.SqlAlgebrizer.Bind(ParseSelect("SELECT SUM(V) OVER (PARTITION BY Id) AS s FROM dbo.U4cInt;"), catalog);
        var winProj = Assert.IsType<SilentScan.Core.Optimizer.Ir.RelProject>(winBound.Root);
        Assert.Equal(SilentScan.Core.TypeInference.SqlTypeCategory.Int, winBound.ColRefs.Get(winProj.OutputCols[0]).Type?.Category);

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM dbo.U4cOrd GROUP BY ROLLUP (Cat);";
            Assert.Equal(2, await CountRowsAsync(connStr, cmd.CommandText));
        }

        var rollupBound = SilentScan.Core.Optimizer.Algebrizer.SqlAlgebrizer.Bind(ParseSelect("SELECT Cat, COUNT(*) AS C FROM dbo.U4cOrd GROUP BY ROLLUP (Cat);"), catalog);
        Assert.Single(FindGroupBys(rollupBound.Root).Single().GroupByCols);

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "UPDATE dbo.U4cOrd SET Cat = 9 FROM dbo.U4cInt i WHERE dbo.U4cOrd.Id = i.Id;";
            var affected = await cmd.ExecuteNonQueryAsync();
            Assert.Equal(1, affected);
        }

        var updStmt = (Microsoft.SqlServer.TransactSql.ScriptDom.UpdateStatement)((Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript)SqlScriptParser.ParseText(
            "u4c.sql",
            "UPDATE dbo.U4cOrd SET Cat = 9 FROM dbo.U4cInt i WHERE dbo.U4cOrd.Id = i.Id;").Fragment!).Batches[0].Statements[0];
        var updBound = SilentScan.Core.Optimizer.Algebrizer.SqlAlgebrizer.Bind(updStmt, catalog);
        var updProps = SilentScan.Core.Optimizer.Ir.LogicalPropertyDeriver.Derive(updBound.Root, updBound.ColRefs);
        Assert.Equal(2, updProps.Tables.Count);
    }

    [Fact]
    public async Task Unit5a_WindowSortElisionPermutedBackwards_AndBatchWindowCompat130_MatchSqlServer2025()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.U5aWin (Id INT NOT NULL PRIMARY KEY CLUSTERED, A INT NOT NULL, B INT NOT NULL, C INT NOT NULL, Pad CHAR(200) NOT NULL DEFAULT 'x');
            CREATE INDEX IX_U5aWin ON dbo.U5aWin (B DESC, A DESC, C ASC);
            CREATE TABLE dbo.U5aCci (Id INT NOT NULL, K INT NOT NULL, V INT NOT NULL);
            CREATE CLUSTERED COLUMNSTORE INDEX CCI_U5aCci ON dbo.U5aCci;
            GO
            WITH N AS (SELECT TOP (2000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT INTO dbo.U5aWin (Id, A, B, C) SELECT n, n % 10, n % 5, n FROM N;
            WITH N AS (SELECT TOP (5000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT INTO dbo.U5aCci (Id, K, V) SELECT n, n % 20, n FROM N;
            GO
            UPDATE STATISTICS dbo.U5aWin WITH FULLSCAN;
            UPDATE STATISTICS dbo.U5aCci WITH FULLSCAN;
            """,
            _databaseName);

        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();

        const string winSql = "SELECT Id, ROW_NUMBER() OVER (PARTITION BY A, B ORDER BY C DESC) AS rn FROM dbo.U5aWin ORDER BY B, A OPTION (MAXDOP 1);";
        Assert.False(await HasPhysicalOpAsync(connStr, winSql, "Sort"));
        var ourWin = CascadesEngine.Optimize(ParseSelect(winSql), catalog, CardinalityModelOptions.New(170), CostModelContext.Serial(170));
        Assert.DoesNotContain("Sort", ourWin.Plan!.Signature(), StringComparison.Ordinal);

        const string parallelBackSql = "SELECT Id, Pad FROM dbo.U5aWin ORDER BY B ASC, A ASC, C DESC OPTION (QUERYTRACEON 8649);";
        var serverXml = await CaptureShowplanAsync(connStr, parallelBackSql);
        var serverDoc = XDocument.Parse(serverXml);
        XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
        var hasParallelBackwardScan = serverDoc.Descendants(ns + "RelOp")
            .Any(e => (string?)e.Attribute("Parallel") is "1" or "true"
                && e.Elements(ns + "IndexScan").Any(s => (string?)s.Attribute("ScanDirection") == "BACKWARD"));
        Assert.False(hasParallelBackwardScan);

        await ExecuteSqlAsync(connStr, "ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 130;");
        var cat130 = await new LiveCatalogReader(connStr).ReadAsync();
        const string cciSql = "SELECT SUM(V) OVER (PARTITION BY K) AS s FROM dbo.U5aCci OPTION (MAXDOP 1);";
        var winMode130 = await GetOperatorExecutionModeAsync(connStr, cciSql, "Window Aggregate");
        Assert.Equal("Batch", winMode130);
        var ourCci130 = CascadesEngine.Optimize(ParseSelect(cciSql), cat130, CardinalityModelOptions.New(130), CostModelContext.From(cat130, statementMaxDop: 1));
        Assert.Contains("Batch", ourCci130.Plan!.Signature(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unit5b_DistinctSemiJoinCountDistinctAndUnrelatedIndexedView_MatchSqlServer2025()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.U5bOrders (Id INT NOT NULL PRIMARY KEY CLUSTERED, Reg INT NOT NULL, Cat INT NOT NULL);
            CREATE TABLE dbo.U5bRegions (Id INT NOT NULL PRIMARY KEY CLUSTERED, RegName NVARCHAR(20) NOT NULL);
            CREATE TABLE dbo.U5bOther (Id INT NOT NULL PRIMARY KEY CLUSTERED, Reg INT NOT NULL);
            GO
            CREATE VIEW dbo.vw_U5bOther WITH SCHEMABINDING AS
            SELECT o.Id, COUNT_BIG(*) AS Cnt FROM dbo.U5bOther o GROUP BY o.Id;
            GO
            CREATE UNIQUE CLUSTERED INDEX IX_vw_U5bOther ON dbo.vw_U5bOther (Id);
            GO
            WITH N AS (SELECT TOP (500) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT INTO dbo.U5bOrders (Id, Reg, Cat) SELECT n, (n % 10) + 1, n % 5 FROM N;
            WITH N AS (SELECT TOP (10) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT INTO dbo.U5bRegions (Id, RegName) SELECT n, CONCAT(N'R', n) FROM N;
            GO
            UPDATE STATISTICS dbo.U5bOrders WITH FULLSCAN;
            UPDATE STATISTICS dbo.U5bRegions WITH FULLSCAN;
            """,
            _databaseName);

        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var ce = CardinalityModelOptions.New(170);

        const string distinctJoinSql = "SELECT DISTINCT o.Id FROM dbo.U5bOrders o INNER JOIN dbo.U5bRegions r ON o.Reg = r.Id OPTION (MAXDOP 1);";
        Assert.Equal(500, await CountRowsAsync(connStr, distinctJoinSql));
        var djOpt = CascadesEngine.Optimize(ParseSelect(distinctJoinSql), catalog, ce, CostModelContext.Serial(170));
        Assert.DoesNotContain("vw_U5bOther", djOpt.Plan!.Signature(), StringComparison.OrdinalIgnoreCase);

        const string countDistSql = "SELECT COUNT(DISTINCT Cat) FROM dbo.U5bOrders OPTION (QUERYTRACEON 8649);";
        Assert.Equal(5, await CountScalarIntAsync(connStr, countDistSql));
        var cdOpt = CascadesEngine.Optimize(ParseSelect(countDistSql), catalog, ce, CostModelContext.From(catalog, statementMaxDop: 4));
        Assert.False(cdOpt.IsUnmodeled);
        Assert.DoesNotContain("Partial Aggregate", cdOpt.Plan!.Signature(), StringComparison.OrdinalIgnoreCase);

        const string nonEquiGbSql = "SELECT o.Id, COUNT(r.Id) AS Cnt FROM dbo.U5bOrders o INNER JOIN dbo.U5bRegions r ON o.Reg < r.Id WHERE o.Id <= 5 GROUP BY o.Id OPTION (MAXDOP 1);";
        Assert.Equal(5, await CountRowsAsync(connStr, nonEquiGbSql));
        var neOpt = CascadesEngine.Optimize(ParseSelect(nonEquiGbSql), catalog, ce, CostModelContext.Serial(170));
        Assert.False(neOpt.IsUnmodeled);
    }

    [Fact]
    public async Task Unit5c_UnionAllMergeOrderAndAliasSortElision_MatchSqlServer2025()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.U5cLeft (Id INT NOT NULL PRIMARY KEY CLUSTERED, V INT NOT NULL, Pad CHAR(120) NOT NULL DEFAULT 'x');
            CREATE TABLE dbo.U5cRight (Id INT NOT NULL PRIMARY KEY CLUSTERED, V INT NOT NULL, Pad CHAR(120) NOT NULL DEFAULT 'y');
            GO
            WITH N AS (SELECT TOP (500) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT INTO dbo.U5cLeft (Id, V) SELECT n * 2, n FROM N;
            WITH N AS (SELECT TOP (500) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT INTO dbo.U5cRight (Id, V) SELECT n * 2 + 1, n FROM N;
            GO
            UPDATE STATISTICS dbo.U5cLeft WITH FULLSCAN;
            UPDATE STATISTICS dbo.U5cRight WITH FULLSCAN;
            """,
            _databaseName);

        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var ce = CardinalityModelOptions.New(170);
        var ctx = CostModelContext.Serial(170);

        const string unionOrderSql = """
            SELECT Id, Pad FROM (
                SELECT Id, Pad FROM dbo.U5cLeft
                UNION ALL
                SELECT Id, Pad FROM dbo.U5cRight
            ) u
            ORDER BY u.Id
            OPTION (MAXDOP 1);
            """;
        Assert.False(await HasPhysicalOpAsync(connStr, unionOrderSql, "Sort"));
        var ourUnion = CascadesEngine.Optimize(ParseSelect(unionOrderSql), catalog, ce, ctx);
        Assert.DoesNotContain("Sort", ourUnion.Plan!.Signature(), StringComparison.Ordinal);

        const string aliasSortSql = "SELECT Id AS AliasedId, Pad FROM dbo.U5cLeft ORDER BY AliasedId OPTION (MAXDOP 1);";
        Assert.False(await HasPhysicalOpAsync(connStr, aliasSortSql, "Sort"));
        var ourAlias = CascadesEngine.Optimize(ParseSelect(aliasSortSql), catalog, ce, ctx);
        Assert.DoesNotContain("Sort", ourAlias.Plan!.Signature(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Unit6a_ParallelismInhibitionAndSortMemoryGrant_MatchSqlServer2025()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.U6aItems (Id INT NOT NULL PRIMARY KEY CLUSTERED, V INT NOT NULL, Pad CHAR(200) NOT NULL DEFAULT 'x');
            GO
            WITH N AS (SELECT TOP (5000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT INTO dbo.U6aItems (Id, V) SELECT n, (n * 37) % 1000 FROM N;
            GO
            UPDATE STATISTICS dbo.U6aItems WITH FULLSCAN;
            """,
            _databaseName);

        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var parCtx = new CostModelContext(4, 5, 1024.0 * 1024.0 * 1024.0, CompatibilityLevel: 170);

        foreach (var serialSql in new[]
        {
            "SELECT MAX(OBJECT_NAME(Id)) FROM dbo.U6aItems OPTION (QUERYTRACEON 8649);",
            "SELECT COUNT(*) FROM dbo.U6aItems WHERE OBJECT_NAME(Id) LIKE 'a%' OPTION (QUERYTRACEON 8649);",
            "SELECT COUNT(*) FROM dbo.U6aItems WHERE OBJECT_NAME(Id) BETWEEN 'a' AND 'z' OPTION (QUERYTRACEON 8649);",
            "SELECT COUNT(*) FROM dbo.U6aItems WHERE CAST(SESSION_CONTEXT(N'k') AS INT) = 1 OPTION (QUERYTRACEON 8649, QUERYTRACEON 11042);",
            "SELECT COUNT(*) FROM dbo.U6aItems WHERE CAST(SESSION_CONTEXT(N'k') AS INT) = 1 OPTION (QUERYTRACEON 8649, USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_140'));",
        })
        {
            var xml = await CaptureShowplanAsync(connStr, serialSql);
            Assert.Contains("NonParallelPlanReason=\"NonParallelizableIntrinsicFunction\"", xml, StringComparison.Ordinal);
            var bound = SqlAlgebrizer.Bind(ParseSelect(serialSql), catalog);
            Assert.Equal(
                EngineNonParallelReason.NonParallelIntrinsic,
                EngineCostingPipeline.EvaluateParallelEligibility(bound.Root, catalog, parCtx, bound.QueryHints));
        }

        const string parallelSessionCtxSql = "SELECT COUNT(*) FROM dbo.U6aItems WHERE CAST(SESSION_CONTEXT(N'k') AS INT) = 1 OPTION (QUERYTRACEON 8649);";
        var parXml = await CaptureShowplanAsync(connStr, parallelSessionCtxSql);
        Assert.DoesNotContain("NonParallelPlanReason=", parXml, StringComparison.Ordinal);
        var parBound = SqlAlgebrizer.Bind(ParseSelect(parallelSessionCtxSql), catalog);
        Assert.Equal(
            EngineNonParallelReason.None,
            EngineCostingPipeline.EvaluateParallelEligibility(parBound.Root, catalog, parCtx, parBound.QueryHints));

        const string sortGrantSql = "SELECT V, COUNT(*) AS c FROM dbo.U6aItems GROUP BY V OPTION (ORDER GROUP, MAXDOP 4, QUERYTRACEON 8649, USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE'));";
        var sortXml = await CaptureShowplanAsync(connStr, sortGrantSql, actualExecutionPlan: true);
        var doc = XDocument.Parse(sortXml);
        var grantInfo = doc.Descendants().First(e => e.Name.LocalName == "MemoryGrantInfo");
        var serialReqKb = double.Parse(grantInfo.Attribute("SerialRequiredMemory")!.Value, CultureInfo.InvariantCulture);
        var serialDesKb = double.Parse(grantInfo.Attribute("SerialDesiredMemory")!.Value, CultureInfo.InvariantCulture);
        var parReqKb = double.Parse(grantInfo.Attribute("RequiredMemory")!.Value, CultureInfo.InvariantCulture);
        var parDesKb = double.Parse(grantInfo.Attribute("DesiredMemory")!.Value, CultureInfo.InvariantCulture);
        Assert.Equal(512.0, serialReqKb, 1);
        Assert.Equal(serialDesKb - serialReqKb, parDesKb - parReqKb, 1);
        var sortGrant = MemoryGrantCalculator.EstimateSortGrant(5000.0, 11, dop: 4);
        Assert.Equal((64.0 + 16.0 * 4.0) * 8.0, sortGrant.RequiredKb, 4);
    }

    private static async Task<int> CountScalarIntAsync(string connectionString, string sql)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private static async Task<string> CaptureShowplanAsync(string connectionString, string sql, bool actualExecutionPlan = false)
    {
        var setKeyword = actualExecutionPlan ? "STATISTICS XML" : "SHOWPLAN_XML";
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync();
        await using (var onCmd = conn.CreateCommand())
        {
            onCmd.CommandText = $"SET {setKeyword} ON;";
            await onCmd.ExecuteNonQueryAsync();
        }

        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            if (!actualExecutionPlan)
            {
                return (string)(await cmd.ExecuteScalarAsync())!;
            }

            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
            }

            Assert.True(await reader.NextResultAsync());
            Assert.True(await reader.ReadAsync());
            return reader.GetString(0);
        }
        finally
        {
            await using var offCmd = conn.CreateCommand();
            offCmd.CommandText = $"SET {setKeyword} OFF;";
            await offCmd.ExecuteNonQueryAsync();
        }
    }

    private static async Task<string?> GetOperatorExecutionModeAsync(string connectionString, string sql, string physicalOp)
    {
        var xml = await CaptureShowplanAsync(connectionString, sql);
        var doc = XDocument.Parse(xml);
        XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
        return doc.Descendants(ns + "RelOp")
            .FirstOrDefault(e => (string?)e.Attribute("PhysicalOp") == physicalOp)
            ?.Attribute("EstimatedExecutionMode")?.Value;
    }

    private static async Task ExecuteSqlAsync(string connectionString, string sql)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private static List<SilentScan.Core.Optimizer.Ir.RelGroupBy> FindGroupBys(SilentScan.Core.Optimizer.Ir.RelOp op)
    {
        var result = new List<SilentScan.Core.Optimizer.Ir.RelGroupBy>();
        void Visit(SilentScan.Core.Optimizer.Ir.RelOp n)
        {
            switch (n)
            {
                case SilentScan.Core.Optimizer.Ir.RelGroupBy gb:
                    result.Add(gb);
                    Visit(gb.Child);
                    break;
                case SilentScan.Core.Optimizer.Ir.RelSelect s:
                    Visit(s.Child);
                    break;
                case SilentScan.Core.Optimizer.Ir.RelProject p:
                    Visit(p.Child);
                    break;
                case SilentScan.Core.Optimizer.Ir.RelJoin j:
                    Visit(j.Left);
                    Visit(j.Right);
                    break;
                case SilentScan.Core.Optimizer.Ir.RelSort so:
                    Visit(so.Child);
                    break;
                case SilentScan.Core.Optimizer.Ir.RelSequenceProject sq:
                    Visit(sq.Child);
                    break;
                case SilentScan.Core.Optimizer.Ir.RelTop t:
                    Visit(t.Child);
                    break;
                case SilentScan.Core.Optimizer.Ir.RelUnionAll u:
                    Visit(u.Left);
                    Visit(u.Right);
                    break;
                case SilentScan.Core.Optimizer.Ir.RelSpool sp:
                    Visit(sp.Child);
                    break;
            }
        }

        Visit(op);
        return result;
    }

    private static List<SilentScan.Core.Optimizer.Ir.RelSelect> FindSelects(SilentScan.Core.Optimizer.Ir.RelOp op)
    {
        var result = new List<SilentScan.Core.Optimizer.Ir.RelSelect>();
        void Visit(SilentScan.Core.Optimizer.Ir.RelOp n)
        {
            switch (n)
            {
                case SilentScan.Core.Optimizer.Ir.RelSelect s:
                    result.Add(s);
                    Visit(s.Child);
                    break;
                case SilentScan.Core.Optimizer.Ir.RelProject p:
                    Visit(p.Child);
                    break;
                case SilentScan.Core.Optimizer.Ir.RelJoin j:
                    Visit(j.Left);
                    Visit(j.Right);
                    break;
                case SilentScan.Core.Optimizer.Ir.RelGroupBy gb:
                    Visit(gb.Child);
                    break;
                case SilentScan.Core.Optimizer.Ir.RelSort so:
                    Visit(so.Child);
                    break;
                case SilentScan.Core.Optimizer.Ir.RelSequenceProject sq:
                    Visit(sq.Child);
                    break;
                case SilentScan.Core.Optimizer.Ir.RelTop t:
                    Visit(t.Child);
                    break;
                case SilentScan.Core.Optimizer.Ir.RelUnionAll u:
                    Visit(u.Left);
                    Visit(u.Right);
                    break;
                case SilentScan.Core.Optimizer.Ir.RelSpool sp:
                    Visit(sp.Child);
                    break;
            }
        }

        Visit(op);
        return result;
    }

    private static async Task<bool> HasAnyLogicalOpAsync(string connectionString, string sql, params string[] logicalOps)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync();
        await using (var onCmd = conn.CreateCommand())
        {
            onCmd.CommandText = "SET SHOWPLAN_XML ON;";
            await onCmd.ExecuteNonQueryAsync();
        }

        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = sql;
            var planXml = (string?)await cmd.ExecuteScalarAsync() ?? string.Empty;
            var doc = XDocument.Parse(planXml);
            XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
            return doc.Descendants(ns + "RelOp")
                .Any(e => e.Attribute("LogicalOp")?.Value is { } op && logicalOps.Contains(op, StringComparer.Ordinal));
        }
        finally
        {
            await using var offCmd = conn.CreateCommand();
            offCmd.CommandText = "SET SHOWPLAN_XML OFF;";
            await offCmd.ExecuteNonQueryAsync();
        }
    }

    private static async Task<int> CountRowsAsync(string connectionString, string sql)
    {
        await using var conn = new SqlConnection(connectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        var count = 0;
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            count++;
        }

        return count;
    }

    private static SilentScan.Core.Optimizer.Ir.RelJoin? FindFirstJoin(SilentScan.Core.Optimizer.Ir.RelOp op) =>
        CollectJoins(op).FirstOrDefault();

    private static List<SilentScan.Core.Optimizer.Ir.RelJoin> CollectJoins(SilentScan.Core.Optimizer.Ir.RelOp op)
    {
        var result = new List<SilentScan.Core.Optimizer.Ir.RelJoin>();
        void Visit(SilentScan.Core.Optimizer.Ir.RelOp node)
        {
            switch (node)
            {
                case SilentScan.Core.Optimizer.Ir.RelJoin j:
                    result.Add(j);
                    Visit(j.Left);
                    Visit(j.Right);
                    break;
                case SilentScan.Core.Optimizer.Ir.RelSelect s:
                    Visit(s.Child);
                    break;
                case SilentScan.Core.Optimizer.Ir.RelProject p:
                    Visit(p.Child);
                    break;
                case SilentScan.Core.Optimizer.Ir.RelGroupBy g:
                    Visit(g.Child);
                    break;
                case SilentScan.Core.Optimizer.Ir.RelSort so:
                    Visit(so.Child);
                    break;
                case SilentScan.Core.Optimizer.Ir.RelSequenceProject sq:
                    Visit(sq.Child);
                    break;
                case SilentScan.Core.Optimizer.Ir.RelTop t:
                    Visit(t.Child);
                    break;
                case SilentScan.Core.Optimizer.Ir.RelUnionAll u:
                    Visit(u.Left);
                    Visit(u.Right);
                    break;
                case SilentScan.Core.Optimizer.Ir.RelSpool sp:
                    Visit(sp.Child);
                    break;
            }
        }

        Visit(op);
        return result;
    }

    private static PhysicalPlanNode? FindNodeByKind(PhysicalPlanNode node, PhysicalOperatorKind kind)
    {
        if (node.Kind == kind)
        {
            return node;
        }

        foreach (var child in node.Children)
        {
            if (FindNodeByKind(child, kind) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    [Fact]
    public async Task SeekPrefixOppositeDirection_PointProductCap64_AndHeapRidLookup_MatchSqlServer2025()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.SeekHeap (A INT NOT NULL, B INT NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x');
            GO
            WITH N AS (SELECT TOP (500) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects)
            INSERT INTO dbo.SeekHeap (A, B) SELECT n, 10 FROM N;
            GO
            CREATE INDEX ix_ab_desc ON dbo.SeekHeap (A ASC, B DESC);
            CREATE INDEX ix_ab_asc ON dbo.SeekHeap (A ASC, B ASC);
            UPDATE STATISTICS dbo.SeekHeap WITH FULLSCAN;
            """,
            _databaseName);

        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var ctx = CostModelContext.From(catalog);
        var ce = CardinalityModelOptions.New(170);

        const string oppDirSql = "SELECT Pad FROM dbo.SeekHeap WITH (INDEX(ix_ab_desc)) WHERE A IN (1, 2) AND B = 10;";
        var oppDirXml = await CaptureShowplanAsync(connStr, oppDirSql);
        var oppDoc = XDocument.Parse(oppDirXml);
        XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
        Assert.Contains(oppDoc.Descendants(ns + "RelOp"), e => e.Attribute("PhysicalOp")?.Value == "RID Lookup");
        var oppSeekCols = oppDoc.Descendants(ns + "SeekKeys").Descendants(ns + "ColumnReference")
            .Select(c => c.Attribute("Column")?.Value).Where(c => c is not null && c != "Bmk1000").Distinct().ToList();
        Assert.Equal(["A"], oppSeekCols);

        var oppOpt = CascadesEngine.Optimize(ParseSelect(oppDirSql), catalog, ce, ctx);
        Assert.NotNull(oppOpt.Plan);
        var oppLookup = FindNodeByKind(oppOpt.Plan!, PhysicalOperatorKind.KeyLookup);
        Assert.NotNull(oppLookup);
        Assert.StartsWith("RID Lookup", oppLookup!.Description, StringComparison.Ordinal);
        Assert.NotNull(FindNodeByKind(oppOpt.Plan!, PhysicalOperatorKind.NestedLoopsJoin));
        Assert.NotNull(FindNodeByKind(oppOpt.Plan!, PhysicalOperatorKind.IndexSeek)!.Details.ResidualPredicate);

        const string capSql = "SELECT Pad FROM dbo.SeekHeap WITH (INDEX(ix_ab_asc)) WHERE A IN (1,2,3,4,5,6,7,8,9) AND B IN (1,2,3,4,5,6,7,8,9);";
        var capXml = await CaptureShowplanAsync(connStr, capSql);
        var capDoc = XDocument.Parse(capXml);
        var capSeekCols = capDoc.Descendants(ns + "SeekKeys").Descendants(ns + "ColumnReference")
            .Select(c => c.Attribute("Column")?.Value).Where(c => c is not null && c != "Bmk1000").Distinct().ToList();
        Assert.Equal(["A"], capSeekCols);

        var capOpt = CascadesEngine.Optimize(ParseSelect(capSql), catalog, ce, ctx);
        Assert.NotNull(capOpt.Plan);
        Assert.NotNull(FindNodeByKind(capOpt.Plan!, PhysicalOperatorKind.NestedLoopsJoin));
        Assert.NotNull(FindNodeByKind(capOpt.Plan!, PhysicalOperatorKind.IndexSeek)!.Details.ResidualPredicate);
    }

    [Fact]
    public async Task DynamicLike_LikeEscape_AndInBetweenImplicitConvert_MatchSqlServer2025()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.LikeStr (
                Id INT NOT NULL PRIMARY KEY CLUSTERED,
                Code VARCHAR(20) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL,
                Pad CHAR(50) NOT NULL DEFAULT 'x'
            );
            GO
            WITH N AS (SELECT TOP (500) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects)
            INSERT INTO dbo.LikeStr (Id, Code) SELECT n, CONCAT('1/', n) FROM N;
            GO
            CREATE INDEX ix_code ON dbo.LikeStr (Code);
            UPDATE STATISTICS dbo.LikeStr WITH FULLSCAN;
            """,
            _databaseName);

        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var ctx = CostModelContext.From(catalog);
        var ce = CardinalityModelOptions.New(170);
        XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

        const string dynLikeSql = "DECLARE @p VARCHAR(20) = '1/%'; SELECT Id FROM dbo.LikeStr WITH (INDEX(ix_code)) WHERE Code LIKE @p;";
        var dynLikeXml = await CaptureShowplanAsync(connStr, dynLikeSql);
        Assert.Contains(XDocument.Parse(dynLikeXml).Descendants(ns + "RelOp"), e => e.Attribute("PhysicalOp")?.Value == "Index Seek");
        var dynOpt = CascadesEngine.Optimize(ParseSelect("SELECT Id FROM dbo.LikeStr WITH (INDEX(ix_code)) WHERE Code LIKE @p;"), catalog, ce, ctx);
        Assert.NotNull(dynOpt.Plan);
        Assert.NotNull(FindNodeByKind(dynOpt.Plan!, PhysicalOperatorKind.IndexSeek));

        const string escLikeSql = "SELECT Id FROM dbo.LikeStr WITH (INDEX(ix_code)) WHERE Code LIKE '1/%%' ESCAPE '/';";
        var escLikeXml = await CaptureShowplanAsync(connStr, escLikeSql);
        Assert.Contains(XDocument.Parse(escLikeXml).Descendants(ns + "RelOp"), e => e.Attribute("PhysicalOp")?.Value == "Index Seek");
        var escOpt = CascadesEngine.Optimize(ParseSelect(escLikeSql), catalog, ce, ctx);
        Assert.True(escOpt.Plan is not null, escOpt.UnmodeledReason);
        Assert.NotNull(FindNodeByKind(escOpt.Plan!, PhysicalOperatorKind.IndexSeek));

        var table = catalog.Find("dbo.LikeStr")!;
        var colTable = new SilentScan.Core.Optimizer.Ir.ColRefTable();
        var codeRef = colTable.AllocateBaseColumn(table, table.Columns[1], "s");
        var ncharType = new SilentScan.Core.TypeInference.SqlType(SilentScan.Core.TypeInference.SqlTypeCategory.NVarChar, Length: 10);
        var inPred = new SilentScan.Core.Optimizer.Ir.ScaInList(
            new SilentScan.Core.Optimizer.Ir.ScaColRef(codeRef),
            SilentScan.Core.Optimizer.Ir.EquatableList.Of<SilentScan.Core.Optimizer.Ir.ScalarOp>(
                new SilentScan.Core.Optimizer.Ir.ScaConst("a", ncharType, false)),
            IsNot: false);
        Assert.True(SilentScan.Core.Optimizer.Algebrizer.ScalarTypeBinder.HasPlanAffectingImplicitConvertOnColumn(inPred, codeRef, colTable, 170));

        var btwPred = new SilentScan.Core.Optimizer.Ir.ScaBetween(
            new SilentScan.Core.Optimizer.Ir.ScaColRef(codeRef),
            new SilentScan.Core.Optimizer.Ir.ScaConst("a", ncharType, false),
            new SilentScan.Core.Optimizer.Ir.ScaConst("z", ncharType, false),
            IsNot: false);
        Assert.True(SilentScan.Core.Optimizer.Algebrizer.ScalarTypeBinder.HasPlanAffectingImplicitConvertOnColumn(btwPred, codeRef, colTable, 170));
    }

    [Fact]
    public async Task ExplicitDateCastStopsSeekPrefix_AndLikeNonLiteralNvarcharScans_WhileEqNvarcharSeeks()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.SeekBatch2 (
                Id INT NOT NULL PRIMARY KEY CLUSTERED,
                Dt DATETIME2(3) NOT NULL,
                K2 INT NOT NULL,
                Code VARCHAR(20) COLLATE Latin1_General_CI_AS NOT NULL,
                Pad CHAR(50) NOT NULL DEFAULT 'x'
            );
            GO
            WITH N AS (SELECT TOP (500) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects)
            INSERT INTO dbo.SeekBatch2 (Id, Dt, K2, Code)
            SELECT n, DATEADD(day, n % 30, CAST('2020-01-01' AS DATETIME2(3))), n % 10, CONCAT('1/', n) FROM N;
            GO
            CREATE INDEX ix_dt_k2 ON dbo.SeekBatch2 (Dt, K2);
            CREATE INDEX ix_code ON dbo.SeekBatch2 (Code);
            UPDATE STATISTICS dbo.SeekBatch2 WITH FULLSCAN;
            """,
            _databaseName);

        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var ctx = CostModelContext.From(catalog);
        var ce = CardinalityModelOptions.New(170);
        XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

        const string dateCastSql = "SELECT Id FROM dbo.SeekBatch2 WITH (INDEX(ix_dt_k2)) WHERE CAST(Dt AS DATE) = '2020-01-02' AND K2 = 5;";
        var dateCastXml = await CaptureShowplanAsync(connStr, dateCastSql);
        var dateSeek = XDocument.Parse(dateCastXml).Descendants(ns + "IndexScan").First();
        Assert.NotNull(dateSeek.Element(ns + "SeekPredicates"));
        Assert.NotNull(dateSeek.Element(ns + "Predicate"));

        var dateOpt = CascadesEngine.Optimize(ParseSelect(dateCastSql), catalog, ce, ctx);
        var dateSeekNode = FindNodeByKind(dateOpt.Plan!, PhysicalOperatorKind.IndexSeek);
        Assert.NotNull(dateSeekNode);
        Assert.NotNull(dateSeekNode!.Details.ResidualPredicate);

        const string likeNvSql = "SELECT Id FROM dbo.SeekBatch2 WITH (INDEX(ix_code)) WHERE Code LIKE CASE WHEN OBJECT_ID('x') IS NULL THEN N'1/%' ELSE N'2/%' END;";
        var likeNvXml = await CaptureShowplanAsync(connStr, likeNvSql);
        Assert.DoesNotContain(XDocument.Parse(likeNvXml).Descendants(ns + "RelOp"), e => e.Attribute("PhysicalOp")?.Value == "Index Seek");
        var likeNvOpt = CascadesEngine.Optimize(ParseSelect(likeNvSql), catalog, ce, ctx);
        Assert.NotNull(likeNvOpt.Plan);
        Assert.Null(FindNodeByKind(likeNvOpt.Plan!, PhysicalOperatorKind.IndexSeek));

        const string eqNvSql = "SELECT Id FROM dbo.SeekBatch2 WITH (INDEX(ix_code)) WHERE Code = CASE WHEN OBJECT_ID('x') IS NULL THEN N'1/1' ELSE N'1/2' END;";
        var eqNvXml = await CaptureShowplanAsync(connStr, eqNvSql);
        Assert.Contains(XDocument.Parse(eqNvXml).Descendants(ns + "RelOp"), e => e.Attribute("PhysicalOp")?.Value == "Index Seek");
        var eqNvOpt = CascadesEngine.Optimize(ParseSelect(eqNvSql), catalog, ce, ctx);
        Assert.NotNull(eqNvOpt.Plan);
        Assert.NotNull(FindNodeByKind(eqNvOpt.Plan!, PhysicalOperatorKind.IndexSeek));
    }

    [Fact]
    public async Task SameColumnOrDisjunction_AndMultiColEquijoin_MatchSqlServer2025EstimateRows()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.CeLeft (
                Id INT NOT NULL PRIMARY KEY CLUSTERED,
                A INT NOT NULL,
                B INT NOT NULL,
                Pad CHAR(40) NOT NULL DEFAULT 'x'
            );
            GO
            CREATE TABLE dbo.CeRight (
                Id INT NOT NULL PRIMARY KEY CLUSTERED,
                A INT NOT NULL,
                B INT NOT NULL,
                Pad CHAR(40) NOT NULL DEFAULT 'y'
            );
            GO
            WITH N AS (SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects)
            INSERT INTO dbo.CeLeft (Id, A, B) SELECT n, n % 10, n % 25 FROM N;
            GO
            WITH N AS (SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects)
            INSERT INTO dbo.CeRight (Id, A, B) SELECT n, n % 10, n % 25 FROM N;
            GO
            CREATE STATISTICS st_l_a ON dbo.CeLeft (A) WITH FULLSCAN;
            CREATE STATISTICS st_l_b ON dbo.CeLeft (B) WITH FULLSCAN;
            CREATE STATISTICS st_r_a ON dbo.CeRight (A) WITH FULLSCAN;
            CREATE STATISTICS st_r_b ON dbo.CeRight (B) WITH FULLSCAN;
            """,
            _databaseName);

        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var ctx = CostModelContext.From(catalog);
        var ce = CardinalityModelOptions.New(170);
        XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

        const string orSql = "SELECT Id FROM dbo.CeLeft WHERE A = 1 OR A = 2 OPTION (MAXDOP 1);";
        var orXml = await CaptureShowplanAsync(connStr, orSql);
        var orServerEst = double.Parse(XDocument.Parse(orXml).Descendants(ns + "RelOp").First().Attribute("EstimateRows")!.Value, CultureInfo.InvariantCulture);
        var orOpt = CascadesEngine.Optimize(ParseSelect(orSql), catalog, ce, ctx);
        Assert.NotNull(orOpt.Plan);
        Assert.InRange(orOpt.Plan!.EstimatedRows, orServerEst * 0.9, orServerEst * 1.1);

        const string joinSql = "SELECT l.Id FROM dbo.CeLeft l INNER JOIN dbo.CeRight r ON l.A = r.A AND l.B = r.B OPTION (MAXDOP 1);";
        var joinXml = await CaptureShowplanAsync(connStr, joinSql);
        var joinServerEst = double.Parse(XDocument.Parse(joinXml).Descendants(ns + "RelOp").First().Attribute("EstimateRows")!.Value, CultureInfo.InvariantCulture);
        var joinOpt = CascadesEngine.Optimize(ParseSelect(joinSql), catalog, ce, ctx);
        Assert.NotNull(joinOpt.Plan);
        Assert.InRange(joinOpt.Plan!.EstimatedRows, joinServerEst * 0.85, joinServerEst * 1.15);

        await new ScriptDeployer(Options).DeployAsync(
            $"""
            ALTER DATABASE [{_databaseName}] SET AUTO_CREATE_STATISTICS OFF;
            GO
            CREATE TABLE dbo.CeNoStats (
                Id INT NOT NULL PRIMARY KEY CLUSTERED,
                X INT NOT NULL
            );
            GO
            WITH N AS (SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects)
            INSERT INTO dbo.CeNoStats (Id, X) SELECT n, n FROM N;
            """,
            _databaseName);
        var noStatsCatalog = await new LiveCatalogReader(connStr).ReadAsync();
        const string btwSql = "SELECT Id FROM dbo.CeNoStats WHERE X BETWEEN 1 AND 10 OPTION (MAXDOP 1);";
        var btwXml = await CaptureShowplanAsync(connStr, btwSql);
        var btwServerEst = double.Parse(XDocument.Parse(btwXml).Descendants(ns + "RelOp").First().Attribute("EstimateRows")!.Value, CultureInfo.InvariantCulture);
        var btwOpt = CascadesEngine.Optimize(ParseSelect(btwSql), noStatsCatalog, ce, CostModelContext.From(noStatsCatalog));
        Assert.NotNull(btwOpt.Plan);
        Assert.InRange(btwOpt.Plan!.EstimatedRows, btwServerEst * 0.9, btwServerEst * 1.1);
    }

    [Fact]
    public async Task DistinctOuterJoinElimination_AndTrivialPlanAbovePointOne_MatchSqlServer2025()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.JeLeft (
                Id INT NOT NULL PRIMARY KEY CLUSTERED,
                K INT NOT NULL
            );
            GO
            CREATE TABLE dbo.JeRightNoUk (
                K INT NOT NULL,
                Val INT NOT NULL
            );
            GO
            WITH N AS (SELECT TOP (500) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects)
            INSERT INTO dbo.JeLeft (Id, K) SELECT n, n % 50 FROM N;
            GO
            WITH N AS (SELECT TOP (200) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects)
            INSERT INTO dbo.JeRightNoUk (K, Val) SELECT n % 50, n FROM N;
            GO
            UPDATE STATISTICS dbo.JeLeft WITH FULLSCAN;
            UPDATE STATISTICS dbo.JeRightNoUk WITH FULLSCAN;
            """,
            _databaseName);

        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var ctx = CostModelContext.From(catalog);
        var ce = CardinalityModelOptions.New(170);
        XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

        const string distinctOjSql = "SELECT DISTINCT l.Id, l.K FROM dbo.JeLeft l LEFT OUTER JOIN dbo.JeRightNoUk r ON l.K = r.K OPTION (MAXDOP 1);";
        var ojXml = await CaptureShowplanAsync(connStr, distinctOjSql);
        var ojTables = XDocument.Parse(ojXml).Descendants(ns + "Object").Select(o => o.Attribute("Table")?.Value).ToList();
        Assert.DoesNotContain("[JeRightNoUk]", ojTables);

        var boundOj = SqlAlgebrizer.Bind(ParseSelect(distinctOjSql), catalog);
        var normOj = QueryNormalizer.Normalize(boundOj.Root, boundOj.ColRefs, catalog);
        var ojOpt = CascadesEngine.OptimizeRelOp(normOj, boundOj.ColRefs, ce, ctx, hints: boundOj.QueryHints, catalog: catalog);
        Assert.NotNull(ojOpt.Plan);
        Assert.Null(FindNodeByKind(ojOpt.Plan!, PhysicalOperatorKind.HashJoin));
        Assert.Null(FindNodeByKind(ojOpt.Plan!, PhysicalOperatorKind.NestedLoopsJoin));
        Assert.Null(FindNodeByKind(ojOpt.Plan!, PhysicalOperatorKind.MergeJoin));
    }

    [Fact]
    public async Task EmptyInputPropagation_AcrossJoinsAggregatesAndUnions_MatchesSqlServer2025()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.EmpLeft (
                Id INT NOT NULL PRIMARY KEY CLUSTERED,
                Val INT NOT NULL
            );
            GO
            CREATE TABLE dbo.EmpRight (
                Id INT NOT NULL PRIMARY KEY CLUSTERED,
                Val INT NOT NULL
            );
            GO
            INSERT INTO dbo.EmpLeft (Id, Val) VALUES (1, 10), (2, 20);
            INSERT INTO dbo.EmpRight (Id, Val) VALUES (1, 100), (2, 200);
            """,
            _databaseName);

        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var ce = CardinalityModelOptions.New(160);
        var ctx = CostModelContext.From(catalog, statementMaxDop: 1);
        var ns = XNamespace.Get("http://schemas.microsoft.com/sqlserver/2004/07/showplan");

        const string innerEmptySql = "SELECT l.Id FROM dbo.EmpLeft l INNER JOIN (SELECT Id FROM dbo.EmpRight WHERE Id = 1 AND Id = 2) r ON l.Id = r.Id OPTION (MAXDOP 1);";
        var innerXml = XDocument.Parse(await CaptureShowplanAsync(connStr, innerEmptySql));
        Assert.DoesNotContain(innerXml.Descendants(ns + "RelOp"), e => e.Attribute("PhysicalOp")?.Value is "Clustered Index Scan" or "Clustered Index Seek");
        var innerBound = SqlAlgebrizer.Bind(ParseSelect(innerEmptySql), catalog);
        var innerNorm = QueryNormalizer.Normalize(innerBound.Root, innerBound.ColRefs, catalog);
        Assert.IsType<SilentScan.Core.Optimizer.Ir.RelConstTableGet>(innerNorm);

        const string lojEmptySql = "SELECT l.Id, r.Val FROM dbo.EmpLeft l LEFT OUTER JOIN (SELECT Id, Val FROM dbo.EmpRight WHERE Id = 1 AND Id = 2) r ON l.Id = r.Id OPTION (MAXDOP 1);";
        var lojXml = XDocument.Parse(await CaptureShowplanAsync(connStr, lojEmptySql));
        Assert.DoesNotContain(lojXml.Descendants(ns + "Object"), e => e.Attribute("Table")?.Value == "[EmpRight]");
        var lojBound = SqlAlgebrizer.Bind(ParseSelect(lojEmptySql), catalog);
        var lojNorm = QueryNormalizer.Normalize(lojBound.Root, lojBound.ColRefs, catalog);
        var lojOpt = CascadesEngine.OptimizeRelOp(lojNorm, lojBound.ColRefs, ce, ctx, hints: lojBound.QueryHints, catalog: catalog);
        Assert.NotNull(lojOpt.Plan);
        Assert.Null(FindNodeByKind(lojOpt.Plan!, PhysicalOperatorKind.HashJoin));
        Assert.Null(FindNodeByKind(lojOpt.Plan!, PhysicalOperatorKind.NestedLoopsJoin));
        Assert.Null(FindNodeByKind(lojOpt.Plan!, PhysicalOperatorKind.MergeJoin));

        const string notExistsEmptySql = "SELECT l.Id FROM dbo.EmpLeft l WHERE NOT EXISTS (SELECT 1 FROM dbo.EmpRight r WHERE r.Id = l.Id AND 1 = 0) OPTION (MAXDOP 1);";
        var notExistsXml = XDocument.Parse(await CaptureShowplanAsync(connStr, notExistsEmptySql));
        Assert.DoesNotContain(notExistsXml.Descendants(ns + "Object"), e => e.Attribute("Table")?.Value == "[EmpRight]");
        var notExistsBound = SqlAlgebrizer.Bind(ParseSelect(notExistsEmptySql), catalog);
        var notExistsNorm = QueryNormalizer.Normalize(notExistsBound.Root, notExistsBound.ColRefs, catalog);
        var notExistsOpt = CascadesEngine.OptimizeRelOp(notExistsNorm, notExistsBound.ColRefs, ce, ctx, hints: notExistsBound.QueryHints, catalog: catalog);
        Assert.NotNull(notExistsOpt.Plan);
        Assert.Null(FindNodeByKind(notExistsOpt.Plan!, PhysicalOperatorKind.HashJoin));
        Assert.Null(FindNodeByKind(notExistsOpt.Plan!, PhysicalOperatorKind.NestedLoopsJoin));
        Assert.Null(FindNodeByKind(notExistsOpt.Plan!, PhysicalOperatorKind.MergeJoin));

        const string existsEmptySql = "SELECT l.Id FROM dbo.EmpLeft l WHERE EXISTS (SELECT 1 FROM dbo.EmpRight r WHERE r.Id = l.Id AND 1 = 0) OPTION (MAXDOP 1);";
        var existsXml = XDocument.Parse(await CaptureShowplanAsync(connStr, existsEmptySql));
        Assert.DoesNotContain(existsXml.Descendants(ns + "RelOp"), e => e.Attribute("PhysicalOp")?.Value is "Clustered Index Scan" or "Clustered Index Seek");
        var existsBound = SqlAlgebrizer.Bind(ParseSelect(existsEmptySql), catalog);
        var existsNorm = QueryNormalizer.Normalize(existsBound.Root, existsBound.ColRefs, catalog);
        Assert.IsType<SilentScan.Core.Optimizer.Ir.RelConstTableGet>(existsNorm);

        const string gbEmptySql = "SELECT l.Id, COUNT(*) AS Cnt FROM dbo.EmpLeft l WHERE l.Id = 1 AND l.Id = 2 GROUP BY l.Id OPTION (MAXDOP 1);";
        var gbXml = XDocument.Parse(await CaptureShowplanAsync(connStr, gbEmptySql));
        Assert.DoesNotContain(gbXml.Descendants(ns + "RelOp"), e => e.Attribute("PhysicalOp")?.Value is "Stream Aggregate" or "Hash Match");
        var gbBound = SqlAlgebrizer.Bind(ParseSelect(gbEmptySql), catalog);
        var gbNorm = QueryNormalizer.Normalize(gbBound.Root, gbBound.ColRefs, catalog);
        Assert.IsType<SilentScan.Core.Optimizer.Ir.RelConstTableGet>(gbNorm);

        const string scalarAggEmptySql = "SELECT COUNT(*) AS Cnt FROM dbo.EmpLeft l WHERE l.Id = 1 AND l.Id = 2 OPTION (MAXDOP 1);";
        var scalarAggXml = XDocument.Parse(await CaptureShowplanAsync(connStr, scalarAggEmptySql));
        var scalarAggRoot = scalarAggXml.Descendants(ns + "RelOp").First();
        Assert.Equal("Constant Scan", scalarAggRoot.Attribute("PhysicalOp")?.Value);
        Assert.Equal("1", scalarAggRoot.Attribute("EstimateRows")?.Value);
        var scalarAggBound = SqlAlgebrizer.Bind(ParseSelect(scalarAggEmptySql), catalog);
        var scalarAggNorm = QueryNormalizer.Normalize(scalarAggBound.Root, scalarAggBound.ColRefs, catalog);
        Assert.IsNotType<SilentScan.Core.Optimizer.Ir.RelConstTableGet>(scalarAggNorm);
        var scalarAggOpt = CascadesEngine.OptimizeRelOp(scalarAggNorm, scalarAggBound.ColRefs, ce, ctx, hints: scalarAggBound.QueryHints, catalog: catalog);
        Assert.NotNull(scalarAggOpt.Plan);
        Assert.Equal(1.0, scalarAggOpt.Plan!.EstimatedRows);
    }

    [Fact]
    public async Task EquivalenceAndEmptyJoinContradiction_MatchesSqlServer2025()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.EqLeft (
                Id INT NOT NULL PRIMARY KEY CLUSTERED,
                A INT NOT NULL,
                B INT NOT NULL
            );
            GO
            CREATE TABLE dbo.EqRight (
                Id INT NOT NULL PRIMARY KEY CLUSTERED,
                Val INT NOT NULL
            );
            GO
            INSERT INTO dbo.EqLeft (Id, A, B) VALUES (5, 5, 5), (6, 6, 6);
            INSERT INTO dbo.EqRight (Id, Val) VALUES (5, 50), (6, 60);
            """,
            _databaseName);

        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var ns = XNamespace.Get("http://schemas.microsoft.com/sqlserver/2004/07/showplan");

        const string singleEqSql = "SELECT Id FROM dbo.EqLeft WHERE A = B AND A = 5 AND B = 6 OPTION (MAXDOP 1);";
        var singleXml = XDocument.Parse(await CaptureShowplanAsync(connStr, singleEqSql));
        Assert.DoesNotContain(singleXml.Descendants(ns + "RelOp"), e => e.Attribute("PhysicalOp")?.Value is "Clustered Index Scan" or "Clustered Index Seek");
        var singleBound = SqlAlgebrizer.Bind(ParseSelect(singleEqSql), catalog);
        var singleNorm = QueryNormalizer.Normalize(singleBound.Root, singleBound.ColRefs, catalog);
        Assert.IsType<SilentScan.Core.Optimizer.Ir.RelConstTableGet>(singleNorm);

        const string joinEqSql = "SELECT l.Id FROM dbo.EqLeft l INNER JOIN dbo.EqRight r ON l.Id = r.Id WHERE l.Id = 5 AND r.Id = 6 OPTION (MAXDOP 1);";
        var joinXml = XDocument.Parse(await CaptureShowplanAsync(connStr, joinEqSql));
        Assert.DoesNotContain(joinXml.Descendants(ns + "RelOp"), e => e.Attribute("PhysicalOp")?.Value is "Clustered Index Scan" or "Clustered Index Seek");
        var joinBound = SqlAlgebrizer.Bind(ParseSelect(joinEqSql), catalog);
        var joinNorm = QueryNormalizer.Normalize(joinBound.Root, joinBound.ColRefs, catalog);
        Assert.IsType<SilentScan.Core.Optimizer.Ir.RelConstTableGet>(joinNorm);

        const string joinSatSql = "SELECT l.Id FROM dbo.EqLeft l INNER JOIN dbo.EqRight r ON l.Id = r.Id WHERE l.Id = 5 AND r.Id = 5 OPTION (MAXDOP 1);";
        var joinSatXml = XDocument.Parse(await CaptureShowplanAsync(connStr, joinSatSql));
        Assert.Contains(joinSatXml.Descendants(ns + "RelOp"), e => e.Attribute("PhysicalOp")?.Value == "Clustered Index Seek");
        var joinSatBound = SqlAlgebrizer.Bind(ParseSelect(joinSatSql), catalog);
        var joinSatNorm = QueryNormalizer.Normalize(joinSatBound.Root, joinSatBound.ColRefs, catalog);
        Assert.IsNotType<SilentScan.Core.Optimizer.Ir.RelConstTableGet>(joinSatNorm);
    }

    [Fact]
    public async Task ConstantScanAndWindowAggregate_EmitDedicatedPhysicalOperatorKinds_MatchingSqlServer2025()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.WinCs (
                Id INT NOT NULL,
                Grp INT NOT NULL,
                Val INT NOT NULL
            );
            GO
            CREATE CLUSTERED COLUMNSTORE INDEX CCI_WinCs ON dbo.WinCs;
            GO
            INSERT INTO dbo.WinCs (Id, Grp, Val) VALUES (1, 1, 10), (2, 1, 20), (3, 2, 30);
            """,
            _databaseName);

        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var ce = CardinalityModelOptions.New(160);
        var ctx = CostModelContext.From(catalog, statementMaxDop: 1);
        var ns = XNamespace.Get("http://schemas.microsoft.com/sqlserver/2004/07/showplan");

        const string constSql = "SELECT Id FROM dbo.WinCs WHERE Id = 1 AND Id = 2 OPTION (MAXDOP 1);";
        var constXml = XDocument.Parse(await CaptureShowplanAsync(connStr, constSql));
        Assert.Equal("Constant Scan", constXml.Descendants(ns + "RelOp").First().Attribute("PhysicalOp")?.Value);
        var constOpt = CascadesEngine.Optimize(ParseSelect(constSql), catalog, ce, ctx);
        Assert.NotNull(constOpt.Plan);
        Assert.Equal(PhysicalOperatorKind.ConstantScan, constOpt.Plan!.Kind);
        var recostedConst = PlanRegressionAnalyzer.RecostPlan(constOpt.Plan!, EmpiricalCardinalityContext.Empty, ctx);
        Assert.Equal(0.0, recostedConst.Cost.IoCost);

        const string winSql = "SELECT Id, SUM(Val) OVER (PARTITION BY Grp) AS S FROM dbo.WinCs OPTION (MAXDOP 1);";
        var winXml = XDocument.Parse(await CaptureShowplanAsync(connStr, winSql));
        Assert.Contains(winXml.Descendants(ns + "RelOp"), e => e.Attribute("PhysicalOp")?.Value == "Window Aggregate");
        var winOpt = CascadesEngine.Optimize(ParseSelect(winSql), catalog, ce, ctx);
        Assert.NotNull(winOpt.Plan);
        Assert.NotNull(FindNodeByKind(winOpt.Plan!, PhysicalOperatorKind.WindowAggregate));
    }

    [Fact]
    public async Task RowModeWindowWithoutPartitionBy_ForcesSerialZone_MatchingSqlServer2025()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.WinPar (
                Id INT IDENTITY(1,1) NOT NULL PRIMARY KEY CLUSTERED,
                Grp INT NOT NULL,
                Val INT NOT NULL
            );
            GO
            UPDATE STATISTICS dbo.WinPar WITH ROWCOUNT = 1000000, PAGECOUNT = 10000;
            """,
            _databaseName);

        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var ce = CardinalityModelOptions.New(160);
        var ctx = CostModelContext.From(catalog, statementMaxDop: 4, batchModeDisabledByHint: true);
        var ns = XNamespace.Get("http://schemas.microsoft.com/sqlserver/2004/07/showplan");

        const string noPartSql = "SELECT Id, SUM(Val) OVER (ORDER BY Val ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) AS S FROM dbo.WinPar OPTION (MAXDOP 4, USE HINT('DISALLOW_BATCH_MODE'));";
        var noPartXml = XDocument.Parse(await CaptureShowplanAsync(connStr, noPartSql));
        var seqOpXml = noPartXml.Descendants(ns + "RelOp").First(e => e.Attribute("PhysicalOp")?.Value == "Sequence Project");
        Assert.Equal("0", seqOpXml.Attribute("Parallel")?.Value);

        var noPartOpt = CascadesEngine.Optimize(ParseSelect(noPartSql), catalog, ce, ctx);
        Assert.NotNull(noPartOpt.Plan);
        var seqNode = FindNodeByKind(noPartOpt.Plan!, PhysicalOperatorKind.Filter);
        Assert.NotNull(seqNode);
        Assert.True(seqNode!.Description is "Sequence Project" or "Window Spool");
        Assert.False(seqNode.IsParallel);
    }

    [Fact]
    public async Task IntersectWithNotNullRightBranch_TightensOutputNullability_MatchingSqlServer2025()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.ILeft (Id INT NULL);
            CREATE TABLE dbo.IRight (Id INT NOT NULL);
            INSERT INTO dbo.ILeft VALUES (1), (NULL);
            INSERT INTO dbo.IRight VALUES (1);
            """,
            _databaseName);

        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var ce = CardinalityModelOptions.New(160);
        var ctx = CostModelContext.From(catalog, statementMaxDop: 1);

        const string sql = "SELECT x.Id FROM (SELECT Id FROM dbo.ILeft INTERSECT SELECT Id FROM dbo.IRight) AS x WHERE x.Id IS NULL OPTION (MAXDOP 1);";
        var xml = XDocument.Parse(await CaptureShowplanAsync(connStr, sql));
        var ns = XNamespace.Get("http://schemas.microsoft.com/sqlserver/2004/07/showplan");
        Assert.Equal("Constant Scan", xml.Descendants(ns + "RelOp").First().Attribute("PhysicalOp")?.Value);

        var opt = CascadesEngine.Optimize(ParseSelect(sql), catalog, ce, ctx);
        Assert.NotNull(opt.Plan);
        Assert.Equal(PhysicalOperatorKind.ConstantScan, opt.Plan!.Kind);
    }

    [Fact]
    public async Task RedundantSelectTrueProjectAndTopOnSingleRow_AreEliminatedMatchingSqlServer2025()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.RedTbl (
                Id INT NOT NULL PRIMARY KEY CLUSTERED,
                Val INT NOT NULL
            );
            GO
            INSERT INTO dbo.RedTbl (Id, Val) VALUES (1, 10), (2, 20), (3, 30);
            """,
            _databaseName);

        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var ce = CardinalityModelOptions.New(160);
        var ctx = CostModelContext.From(catalog, statementMaxDop: 1);
        var ns = XNamespace.Get("http://schemas.microsoft.com/sqlserver/2004/07/showplan");

        const string selTrueSql = "SELECT Id FROM dbo.RedTbl WHERE 1 = 1 OPTION (MAXDOP 1);";
        var selTrueXml = XDocument.Parse(await CaptureShowplanAsync(connStr, selTrueSql));
        Assert.DoesNotContain(selTrueXml.Descendants(ns + "RelOp"), e => e.Attribute("PhysicalOp")?.Value == "Filter");
        var selTrueOpt = CascadesEngine.Optimize(ParseSelect(selTrueSql), catalog, ce, ctx);
        Assert.NotNull(selTrueOpt.Plan);
        Assert.Null(FindNodeByKind(selTrueOpt.Plan!, PhysicalOperatorKind.Filter));

        const string topPercentSql = "SELECT TOP (100) PERCENT Id FROM dbo.RedTbl OPTION (MAXDOP 1);";
        var topPercentXml = XDocument.Parse(await CaptureShowplanAsync(connStr, topPercentSql));
        Assert.DoesNotContain(topPercentXml.Descendants(ns + "RelOp"), e => e.Attribute("PhysicalOp")?.Value == "Top");
        var topPercentOpt = CascadesEngine.Optimize(ParseSelect(topPercentSql), catalog, ce, ctx);
        Assert.NotNull(topPercentOpt.Plan);
        Assert.Null(FindNodeByKind(topPercentOpt.Plan!, PhysicalOperatorKind.Top));

        const string topMultiSql = "SELECT TOP (5) Id FROM dbo.RedTbl OPTION (MAXDOP 1);";
        var topMultiXml = XDocument.Parse(await CaptureShowplanAsync(connStr, topMultiSql));
        Assert.Contains(topMultiXml.Descendants(ns + "RelOp"), e => e.Attribute("PhysicalOp")?.Value == "Top");
        var topMultiOpt = CascadesEngine.Optimize(ParseSelect(topMultiSql), catalog, ce, ctx);
        Assert.NotNull(topMultiOpt.Plan);
        Assert.NotNull(FindNodeByKind(topMultiOpt.Plan!, PhysicalOperatorKind.Top));
    }

    [Fact]
    public async Task LikeUpperBound_OnBinaryCollation_DetectsContradictionMatchingSqlServer2025()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.BinLike (
                Id INT NOT NULL PRIMARY KEY CLUSTERED,
                Code VARCHAR(20) COLLATE Latin1_General_100_BIN2 NOT NULL
            );
            GO
            INSERT INTO dbo.BinLike (Id, Code) VALUES (1, 'abcz'), (2, 'abd');
            """,
            _databaseName);

        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var ns = XNamespace.Get("http://schemas.microsoft.com/sqlserver/2004/07/showplan");

        const string contraSql = "SELECT Id FROM dbo.BinLike WHERE Code LIKE 'abc%' AND Code = 'abd' OPTION (MAXDOP 1);";
        var contraXml = XDocument.Parse(await CaptureShowplanAsync(connStr, contraSql));
        Assert.DoesNotContain(contraXml.Descendants(ns + "RelOp"), e => e.Attribute("PhysicalOp")?.Value is "Clustered Index Scan" or "Clustered Index Seek");
        var contraBound = SqlAlgebrizer.Bind(ParseSelect(contraSql), catalog);
        var contraNorm = QueryNormalizer.Normalize(contraBound.Root, contraBound.ColRefs, catalog);
        Assert.IsType<SilentScan.Core.Optimizer.Ir.RelConstTableGet>(contraNorm);

        const string satSql = "SELECT Id FROM dbo.BinLike WHERE Code LIKE 'abc%' AND Code = 'abcz' OPTION (MAXDOP 1);";
        var satXml = XDocument.Parse(await CaptureShowplanAsync(connStr, satSql));
        Assert.Contains(satXml.Descendants(ns + "RelOp"), e => e.Attribute("PhysicalOp")?.Value == "Clustered Index Scan");
        var satBound = SqlAlgebrizer.Bind(ParseSelect(satSql), catalog);
        var satNorm = QueryNormalizer.Normalize(satBound.Root, satBound.ColRefs, catalog);
        Assert.IsNotType<SilentScan.Core.Optimizer.Ir.RelConstTableGet>(satNorm);
    }

    [Theory]
    [InlineData("Bin > 'B1' AND Bin < 'a1'")]
    [InlineData("Bin > 'b1' AND Bin < 'a1'")]
    [InlineData("Bin = 'B1' AND Bin = 'b1'")]
    [InlineData("Cs > 'B1' AND Cs < 'a1'")]
    [InlineData("Cs > 'b1' AND Cs < 'B1'")]
    [InlineData("Cs = 'B1' AND Cs = 'b1'")]
    [InlineData("Ci > 'B1' AND Ci < 'a1'")]
    [InlineData("Ci = 'B1' AND Ci = 'b1'")]
    [InlineData("Ci > 'a_' AND Ci < 'a1'")]
    [InlineData("Ci > 'b1' AND Ci < 'C1'")]
    public async Task StringRangeContradiction_IsClaimedOnlyWhereTheServerFindsIt(string predicate)
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            IF OBJECT_ID('dbo.StrDom') IS NULL
            BEGIN
                CREATE TABLE dbo.StrDom (
                    Id INT NOT NULL PRIMARY KEY CLUSTERED,
                    Bin VARCHAR(20) COLLATE Latin1_General_100_BIN2 NOT NULL,
                    Cs VARCHAR(20) COLLATE Latin1_General_CS_AS NOT NULL,
                    Ci VARCHAR(20) COLLATE Latin1_General_CI_AS NOT NULL
                );
                INSERT INTO dbo.StrDom VALUES (1, 'a1', 'a1', 'a1'), (2, 'B1', 'B1', 'B1'), (3, 'b1', 'b1', 'b1');
            END
            """,
            _databaseName);

        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var ns = XNamespace.Get("http://schemas.microsoft.com/sqlserver/2004/07/showplan");
        var sql = $"SELECT Id FROM dbo.StrDom WHERE {predicate} OPTION (MAXDOP 1);";
        var xml = XDocument.Parse(await CaptureShowplanAsync(connStr, sql));
        var serverFindsContradiction = !xml.Descendants(ns + "RelOp").Any(e => e.Attribute("PhysicalOp")?.Value is "Clustered Index Scan" or "Clustered Index Seek");
        var bound = SqlAlgebrizer.Bind(ParseSelect(sql), catalog);
        var normalized = QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog);
        if (normalized is SilentScan.Core.Optimizer.Ir.RelConstTableGet)
        {
            Assert.True(serverFindsContradiction);
        }
    }

    [Fact]
    public async Task BatchModeRowstore_TraceFlag11080Disables_AndWindowAggregateEligible_MatchSqlServer()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.BatchFact (
                FactId INT NOT NULL PRIMARY KEY CLUSTERED,
                Grp INT NOT NULL,
                Val INT NOT NULL
            );
            GO
            WITH N AS (
                SELECT TOP (150000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT INTO dbo.BatchFact (FactId, Grp, Val)
            SELECT n, ((n - 1) % 100) + 1, n % 1000 FROM N;
            GO
            UPDATE STATISTICS dbo.BatchFact WITH FULLSCAN;
            """,
            _databaseName);

        var connectionString = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();

        const string aggSql = "SELECT Grp, SUM(Val) FROM dbo.BatchFact GROUP BY Grp OPTION (MAXDOP 4);";
        const string tf11080Sql = "SELECT Grp, SUM(Val) FROM dbo.BatchFact GROUP BY Grp OPTION (MAXDOP 4, QUERYTRACEON 11080);";
        const string winSql = "SELECT FactId, SUM(Val) OVER (PARTITION BY Grp) FROM dbo.BatchFact OPTION (MAXDOP 4);";

        Assert.True(await HasBatchModeAtCompatAsync(connectionString, aggSql, 150));
        Assert.False(await HasBatchModeAtCompatAsync(connectionString, tf11080Sql, 150));
        Assert.True(await HasBatchModeAtCompatAsync(connectionString, winSql, 150));

        var enabledCtx = CostModelContext.From(catalog, compatibilityLevelOverride: 150);
        Assert.True(enabledCtx.BatchModeEnabled);

        catalog.EnabledGlobalTraceFlags = new HashSet<int> { 11080 };
        var tfDisabledCtx = CostModelContext.From(catalog, compatibilityLevelOverride: 150);
        Assert.False(tfDisabledCtx.BatchModeEnabled);

        var winNode = new PhysicalPlanNode(
            PhysicalOperatorKind.WindowAggregate,
            "Window Aggregate",
            150_000.0,
            24,
            new OperatorCost(0.1, 0.0, 0.1, 0.1, 150_000.0),
            [],
            new PhysicalPlanMetadata())
        {
            IsBatchMode = true,
        };

        Assert.True(EngineOperatorCostVerifier.IsBatchModeEligible(winNode, enabledCtx, 150));
        Assert.False(EngineOperatorCostVerifier.IsBatchModeEligible(winNode, tfDisabledCtx, 150));
    }

    [Fact]
    public async Task MergeOnSearchCondition_AndDerivedSource_BindJoinPredicates_MatchSqlServer()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.MergeTarget (Id INT NOT NULL PRIMARY KEY, Val INT NOT NULL);
            CREATE TABLE dbo.MergeSource (Id INT NOT NULL PRIMARY KEY, Val INT NOT NULL);
            GO
            WITH N AS (
                SELECT TOP (500) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT INTO dbo.MergeTarget (Id, Val) SELECT n, n FROM N;
            INSERT INTO dbo.MergeSource (Id, Val) SELECT Id, Val FROM dbo.MergeTarget;
            UPDATE STATISTICS dbo.MergeTarget WITH FULLSCAN;
            UPDATE STATISTICS dbo.MergeSource WITH FULLSCAN;
            """,
            _databaseName);

        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();

        const string mergeSql = """
            MERGE dbo.MergeTarget AS t
            USING (SELECT Id, Val FROM dbo.MergeSource WHERE Val > 0) AS s
            ON t.Id = s.Id
            WHEN MATCHED THEN UPDATE SET t.Val = s.Val;
            """;

        var planXml = XDocument.Parse(await CaptureShowplanAsync(connStr, mergeSql));
        var ns = XNamespace.Get("http://schemas.microsoft.com/sqlserver/2004/07/showplan");
        var rootRelOp = planXml.Descendants(ns + "StmtSimple").First().Descendants(ns + "RelOp").First();
        var estRows = double.Parse(rootRelOp.Attribute("EstimateRows")!.Value, CultureInfo.InvariantCulture);
        Assert.True(estRows <= 1000.0, $"Expected equi-join estimate <= 1000, got {estRows}");

        var parsed = SqlScriptParser.ParseText("merge.sql", mergeSql);
        var script = (Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript)parsed.Fragment!;
        var mergeStmt = script.Batches.SelectMany(b => b.Statements).OfType<Microsoft.SqlServer.TransactSql.ScriptDom.MergeStatement>().Single();
        var bound = SqlAlgebrizer.Bind(mergeStmt, catalog);
        var join = Assert.IsType<SilentScan.Core.Optimizer.Ir.RelJoin>(bound.Root);
        Assert.NotEmpty(join.Predicates);
        Assert.IsNotType<SilentScan.Core.Optimizer.Ir.RelConstTableGet>(join.Right);
    }

    [Fact]
    public async Task PruneUnusedColumns_PreservesPivotAndWindowAggregateInputs_MatchSqlServer()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.PivotSrc (
                Id INT NOT NULL PRIMARY KEY CLUSTERED,
                Grp INT NOT NULL,
                Cat VARCHAR(10) NOT NULL,
                Amt BIGINT NOT NULL
            );
            GO
            CREATE NONCLUSTERED INDEX IX_PivotSrc_Grp ON dbo.PivotSrc (Grp);
            GO
            INSERT INTO dbo.PivotSrc (Id, Grp, Cat, Amt) VALUES (1, 1, 'A', 10), (2, 1, 'B', 20);
            """,
            _databaseName);

        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var ns = XNamespace.Get("http://schemas.microsoft.com/sqlserver/2004/07/showplan");

        const string winSql = "SELECT Id, SUM(Amt) OVER (PARTITION BY Grp) FROM dbo.PivotSrc;";
        var winXml = XDocument.Parse(await CaptureShowplanAsync(connStr, winSql));
        var winCols = winXml.Descendants(ns + "OutputList").Descendants(ns + "ColumnReference")
            .Select(c => c.Attribute("Column")?.Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Amt", winCols);

        var winBound = SqlAlgebrizer.Bind(ParseSelect(winSql), catalog);
        var winNorm = QueryNormalizer.Normalize(winBound.Root, winBound.ColRefs, catalog);
        var winGet = FindFirstRelGet(winNorm);
        Assert.NotNull(winGet);
        Assert.Contains(winGet!.OutputCols, c => string.Equals(winBound.ColRefs.Get(c).BaseColumnName, "Amt", StringComparison.OrdinalIgnoreCase));

        const string pivotSql = "SELECT Id, [A], [B] FROM (SELECT Id, Cat, Amt FROM dbo.PivotSrc) s PIVOT (SUM(Amt) FOR Cat IN ([A], [B])) p;";
        var pivotXml = XDocument.Parse(await CaptureShowplanAsync(connStr, pivotSql));
        var pivotCols = pivotXml.Descendants(ns + "RelOp")
            .Where(r => r.Attribute("PhysicalOp")?.Value?.Contains("Scan", StringComparison.OrdinalIgnoreCase) == true)
            .Descendants(ns + "ColumnReference")
            .Select(c => c.Attribute("Column")?.Value)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        Assert.Contains("Cat", pivotCols);
        Assert.Contains("Amt", pivotCols);

        var pivotBound = SqlAlgebrizer.Bind(ParseSelect(pivotSql), catalog);
        var pivotNorm = QueryNormalizer.Normalize(pivotBound.Root, pivotBound.ColRefs, catalog);
        var pivotGet = FindFirstRelGet(pivotNorm);
        Assert.NotNull(pivotGet);
        Assert.Contains(pivotGet!.OutputCols, c => string.Equals(pivotBound.ColRefs.Get(c).BaseColumnName, "Cat", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(pivotGet.OutputCols, c => string.Equals(pivotBound.ColRefs.Get(c).BaseColumnName, "Amt", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task BatchModeOnRowstore_LobOutputColumnDisablesBatchMode_MatchSqlServer()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.BatchLobFact (
                FactId INT NOT NULL PRIMARY KEY CLUSTERED,
                Grp INT NOT NULL,
                Val INT NOT NULL,
                Payload NVARCHAR(MAX) NULL
            );
            GO
            WITH N AS (
                SELECT TOP (150000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT INTO dbo.BatchLobFact (FactId, Grp, Val, Payload)
            SELECT n, ((n - 1) % 100) + 1, n % 1000, N'x' FROM N;
            GO
            UPDATE STATISTICS dbo.BatchLobFact WITH FULLSCAN;
            """,
            _databaseName);

        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();

        const string nonLobSql = "SELECT Grp, SUM(Val) FROM dbo.BatchLobFact GROUP BY Grp OPTION (MAXDOP 4);";
        const string lobSql = "SELECT Grp, MAX(Payload) FROM dbo.BatchLobFact GROUP BY Grp OPTION (MAXDOP 4);";

        Assert.True(await HasBatchModeAtCompatAsync(connStr, nonLobSql, 150));
        Assert.False(await HasBatchModeAtCompatAsync(connStr, lobSql, 150));

        var ce = CardinalityModelOptions.New(150);
        var costCtx = CostModelContext.From(catalog, statementMaxDop: 4, compatibilityLevelOverride: 150);

        var nonLobBound = SqlAlgebrizer.Bind(ParseSelect(nonLobSql), catalog);
        var nonLobNorm = QueryNormalizer.Normalize(nonLobBound.Root, nonLobBound.ColRefs, catalog);
        var nonLobPlan = CascadesEngine.OptimizeRelOp(nonLobNorm, nonLobBound.ColRefs, ce, costCtx).Plan!;
        Assert.True(HasAnyBatchModeNode(nonLobPlan));

        var lobBound = SqlAlgebrizer.Bind(ParseSelect(lobSql), catalog);
        var lobNorm = QueryNormalizer.Normalize(lobBound.Root, lobBound.ColRefs, catalog);
        var lobPlan = CascadesEngine.OptimizeRelOp(lobNorm, lobBound.ColRefs, ce, costCtx).Plan!;
        Assert.False(HasAnyBatchModeNode(lobPlan));
    }

    [Theory]
    [InlineData(
        "SELECT Id, SUM(Val) OVER w FROM dbo.NamedWin WINDOW w AS (PARTITION BY Grp ORDER BY Val) OPTION (MAXDOP 1);",
        "SELECT Id, SUM(Val) OVER (PARTITION BY Grp ORDER BY Val) FROM dbo.NamedWin OPTION (MAXDOP 1);")]
    [InlineData(
        "SELECT Id, ROW_NUMBER() OVER (w ORDER BY Val) FROM dbo.NamedWin WINDOW w AS (PARTITION BY Grp) OPTION (MAXDOP 1);",
        "SELECT Id, ROW_NUMBER() OVER (PARTITION BY Grp ORDER BY Val) FROM dbo.NamedWin OPTION (MAXDOP 1);")]
    [InlineData(
        "SELECT Id, COUNT(*) OVER w2 FROM dbo.NamedWin WINDOW w1 AS (PARTITION BY Grp), w2 AS (w1 ORDER BY Val) OPTION (MAXDOP 1);",
        "SELECT Id, COUNT(*) OVER (PARTITION BY Grp ORDER BY Val) FROM dbo.NamedWin OPTION (MAXDOP 1);")]
    public async Task NamedWindow_IsBoundLikeTheSameWindowWrittenInline_MatchingSqlServer(string named, string inline)
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.NamedWin (Id INT NOT NULL PRIMARY KEY CLUSTERED, Grp INT NOT NULL, Val INT NOT NULL);
            GO
            UPDATE STATISTICS dbo.NamedWin WITH ROWCOUNT = 100000, PAGECOUNT = 1000;
            """,
            _databaseName);

        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var ce = CardinalityModelOptions.New(160);
        var ctx = CostModelContext.From(catalog, statementMaxDop: 1);
        var ns = XNamespace.Get("http://schemas.microsoft.com/sqlserver/2004/07/showplan");

        List<string?> ServerOperators(string xml) =>
            [.. XDocument.Parse(xml).Descendants(ns + "RelOp").Select(e => e.Attribute("PhysicalOp")?.Value)];

        Assert.Equal(
            ServerOperators(await CaptureShowplanAsync(connStr, inline)),
            ServerOperators(await CaptureShowplanAsync(connStr, named)));

        static List<PhysicalOperatorKind> ModelOperators(PhysicalPlanNode node) =>
            [node.Kind, .. node.Children.SelectMany(ModelOperators)];

        Assert.Equal(
            ModelOperators(CascadesEngine.Optimize(ParseSelect(inline), catalog, ce, ctx).Plan!),
            ModelOperators(CascadesEngine.Optimize(ParseSelect(named), catalog, ce, ctx).Plan!));
    }

    [Theory]
    [InlineData("SELECT a.Id FROM dbo.AntiL a LEFT JOIN dbo.AntiR b ON a.Id = b.Id WHERE b.Id IS NULL;", 170, true)]
    [InlineData("SELECT a.Id FROM dbo.AntiL a LEFT JOIN dbo.AntiR b ON a.Id = b.Id WHERE b.Req IS NULL;", 170, true)]
    [InlineData("SELECT a.Id FROM dbo.AntiL a LEFT JOIN dbo.AntiR b ON a.K = b.K WHERE b.K IS NULL;", 170, true)]
    [InlineData("SELECT a.Id, b.Req FROM dbo.AntiL a LEFT JOIN dbo.AntiR b ON a.Id = b.Id WHERE b.Id IS NULL;", 170, true)]
    [InlineData("SELECT a.Id FROM dbo.AntiL a LEFT JOIN dbo.AntiR b ON a.Id = b.Id WHERE b.K IS NULL;", 170, false)]
    [InlineData("SELECT a.Id FROM dbo.AntiL a LEFT JOIN dbo.AntiR b ON a.Id = b.Id WHERE b.Id IS NULL;", 160, false)]
    [InlineData("SELECT a.Id FROM dbo.AntiR b RIGHT JOIN dbo.AntiL a ON a.Id = b.Id WHERE b.Id IS NULL;", 170, true)]
    [InlineData("SELECT a.Id FROM dbo.AntiR b RIGHT JOIN dbo.AntiL a ON a.Id = b.Id WHERE b.Id IS NULL OPTION (FORCE ORDER);", 170, false)]
    [InlineData("SELECT a.Id FROM dbo.AntiL a LEFT JOIN dbo.AntiR b ON a.Id = b.Id WHERE b.Id IS NULL OPTION (FORCE ORDER);", 170, true)]
    [InlineData("SELECT a.Id FROM dbo.AntiR b RIGHT HASH JOIN dbo.AntiL a ON a.Id = b.Id WHERE b.Id IS NULL;", 170, false)]
    [InlineData("SELECT a.Id FROM dbo.AntiL a LEFT HASH JOIN dbo.AntiR b ON a.Id = b.Id WHERE b.Id IS NULL;", 170, true)]
    [InlineData("SELECT a.Id FROM dbo.AntiL a LEFT JOIN dbo.AntiR b ON a.Id = b.Id WHERE b.Id IS NULL AND b.K IS NULL;", 170, true)]
    [InlineData("SELECT a.Id FROM dbo.AntiL a LEFT JOIN dbo.AntiR b ON a.Id = b.Id WHERE b.Id IS NULL AND a.K = 1;", 170, true)]
    [InlineData("SELECT a.Id FROM dbo.AntiL a LEFT JOIN dbo.AntiR b ON a.Id = b.Id WHERE b.Id IS NULL OR a.K = 5;", 170, false)]
    [InlineData("SELECT a.Id FROM dbo.AntiL a LEFT JOIN dbo.AntiR b ON a.Id = b.Id WHERE b.Id IS NULL OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_170'));", 160, true)]
    [InlineData("SELECT a.Id FROM dbo.AntiL a LEFT JOIN dbo.AntiR b ON a.Id = b.Id WHERE b.Id IS NULL OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_160'));", 170, false)]
    public async Task OuterJoinKeptOnlyForUnmatchedRows_IsNormalizedToAntiSemiJoin_MatchingSqlServer(string sql, int compatibilityLevel, bool antiSemi)
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.AntiL (Id INT NOT NULL PRIMARY KEY, K INT NULL);
            CREATE TABLE dbo.AntiR (Id INT NOT NULL PRIMARY KEY, K INT NULL, Req INT NOT NULL);
            GO
            INSERT INTO dbo.AntiL SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)), 1 FROM sys.all_columns;
            INSERT INTO dbo.AntiR SELECT Id, K, 1 FROM dbo.AntiL;
            """,
            _databaseName);

        await new DatabaseProvisioner(Options).SetCompatibilityLevelAsync(_databaseName, compatibilityLevel);

        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();

        var plan = await CaptureShowplanAsync(connStr, sql);
        Assert.Equal(antiSemi, plan.Contains("Anti Semi Join", StringComparison.Ordinal));

        var bound = SqlAlgebrizer.Bind(ParseSelect(sql), catalog);
        var normalized = QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog, hints: bound.QueryHints);
        Assert.Equal(antiSemi, ContainsAntiSemiJoin(normalized));
    }

    private static bool ContainsAntiSemiJoin(RelOp op) => op switch
    {
        RelJoin join => join.Kind == JoinKind.LeftAntiSemi || ContainsAntiSemiJoin(join.Left) || ContainsAntiSemiJoin(join.Right),
        RelSelect select => ContainsAntiSemiJoin(select.Child),
        RelProject project => ContainsAntiSemiJoin(project.Child),
        _ => false,
    };

    [Theory]
    [InlineData("SELECT Grp, MAX(Label) FROM dbo.BatchTextFact GROUP BY Grp OPTION (MAXDOP 4);")]
    [InlineData("SELECT Grp, MIN(Code) FROM dbo.BatchTextFact GROUP BY Grp OPTION (MAXDOP 4);")]
    [InlineData("SELECT Grp, MIN(Label) OVER (PARTITION BY Grp) FROM dbo.BatchTextFact OPTION (MAXDOP 4);")]
    [InlineData("SELECT Grp, FIRST_VALUE(FactId) OVER (PARTITION BY Grp ORDER BY FactId) FROM dbo.BatchTextFact OPTION (MAXDOP 4);")]
    [InlineData("SELECT Grp, LAST_VALUE(FactId) OVER (PARTITION BY Grp ORDER BY FactId) FROM dbo.BatchTextFact OPTION (MAXDOP 4);")]
    [InlineData("SELECT Grp, CHECKSUM_AGG(FactId) OVER (PARTITION BY Grp) FROM dbo.BatchTextFact OPTION (MAXDOP 4);")]
    public async Task BatchModeOnRowstore_MinMaxOverStringOrBinaryStaysInRowMode_MatchSqlServer(string sql)
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.BatchTextFact (
                FactId INT NOT NULL PRIMARY KEY CLUSTERED,
                Grp INT NOT NULL,
                Label VARCHAR(50) NOT NULL,
                Code VARBINARY(16) NOT NULL
            );
            GO
            WITH N AS (
                SELECT TOP (150000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT INTO dbo.BatchTextFact (FactId, Grp, Label, Code)
            SELECT n, ((n - 1) % 100) + 1, 'x', 0x01 FROM N;
            GO
            UPDATE STATISTICS dbo.BatchTextFact WITH FULLSCAN;
            """,
            _databaseName);

        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();

        var serverBatch = await HasBatchModeAggregateAtCompatAsync(connStr, sql, 160);
        Assert.False(serverBatch);

        var bound = SqlAlgebrizer.Bind(ParseSelect(sql), catalog);
        var normalized = QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog);
        var plan = CascadesEngine.OptimizeRelOp(
            normalized, bound.ColRefs, CardinalityModelOptions.New(160),
            CostModelContext.From(catalog, statementMaxDop: 4, compatibilityLevelOverride: 160)).Plan!;
        Assert.False(HasBatchModeAggregate(plan));
    }

    private static bool HasBatchModeAggregate(PhysicalPlanNode node) =>
        (node.IsBatchMode && node.Kind is PhysicalOperatorKind.HashAggregate or PhysicalOperatorKind.WindowAggregate) || node.Children.Any(HasBatchModeAggregate);

    private static async Task<bool> HasBatchModeAggregateAtCompatAsync(string connectionString, string sql, int compatibilityLevel)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using (var compat = connection.CreateCommand())
        {
            compat.CommandText = $"ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = {compatibilityLevel};";
            await compat.ExecuteNonQueryAsync();
        }

        await using (var on = connection.CreateCommand())
        {
            on.CommandText = "SET STATISTICS XML ON;";
            await on.ExecuteNonQueryAsync();
        }

        var documents = new List<string>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = sql;
            await using var reader = await command.ExecuteReaderAsync();
            do
            {
                while (await reader.ReadAsync())
                {
                    if (reader.FieldCount == 1 && reader.GetFieldType(0) == typeof(string) && reader.GetString(0).Contains("ShowPlanXML", StringComparison.Ordinal))
                    {
                        documents.Add(reader.GetString(0));
                    }
                }
            }
            while (await reader.NextResultAsync());
        }

        return documents.SelectMany(plan => XDocument.Parse(plan).Descendants())
            .Where(e => e.Name.LocalName == "RelOp" && (string?)e.Attribute("LogicalOp") == "Aggregate")
            .Any(e => e.Descendants().Any(d => (string?)d.Attribute("ActualExecutionMode") == "Batch" && d.Ancestors().First(a => a.Name.LocalName == "RelOp") == e));
    }

    private static bool HasAnyBatchModeNode(PhysicalPlanNode node) =>
        node.IsBatchMode || node.Children.Any(HasAnyBatchModeNode);

    private static SilentScan.Core.Optimizer.Ir.RelGet? FindFirstRelGet(SilentScan.Core.Optimizer.Ir.RelOp op) => op switch
    {
        SilentScan.Core.Optimizer.Ir.RelGet g => g,
        SilentScan.Core.Optimizer.Ir.RelSelect s => FindFirstRelGet(s.Child),
        SilentScan.Core.Optimizer.Ir.RelProject p => FindFirstRelGet(p.Child),
        SilentScan.Core.Optimizer.Ir.RelGroupBy gb => FindFirstRelGet(gb.Child),
        SilentScan.Core.Optimizer.Ir.RelSort so => FindFirstRelGet(so.Child),
        SilentScan.Core.Optimizer.Ir.RelSequenceProject sp => FindFirstRelGet(sp.Child),
        SilentScan.Core.Optimizer.Ir.RelTop t => FindFirstRelGet(t.Child),
        _ => null,
    };
}
