using System.Globalization;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Catalog;
using SilentScan.Core.Common;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class CardinalityEstimatorParityOracleTests : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private readonly string _databaseName = $"{nameof(CardinalityEstimatorParityOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync() => await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    [Fact]
    public async Task FilterJoinGroupByAndTopEstimates_MatchSqlServer2025Showplan()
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
                StatusCode INT NOT NULL,
                Amount INT NOT NULL
            );
            GO
            WITH R AS (
                SELECT TOP (20) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects
            )
            INSERT INTO dbo.Regions (RegionCode, RegionName)
            SELECT n, CONCAT(N'Region-', n) FROM R;
            GO
            WITH N AS (
                SELECT TOP (2000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT INTO dbo.Orders (OrderId, RegionCode, CategoryCode, StatusCode, Amount)
            SELECT n,
                   ((n - 1) % 20) + 1,
                   ((n - 1) % 10) + 1,
                   CASE WHEN n <= 1200 THEN 1 ELSE (n % 4) + 2 END,
                   (n * 3) % 500
            FROM N;
            GO
            CREATE STATISTICS ST_Orders_Region ON dbo.Orders (RegionCode) WITH FULLSCAN;
            CREATE STATISTICS ST_Orders_Category ON dbo.Orders (CategoryCode) WITH FULLSCAN;
            CREATE STATISTICS ST_Orders_Status ON dbo.Orders (StatusCode) WITH FULLSCAN;
            CREATE STATISTICS ST_Orders_Amount ON dbo.Orders (Amount) WITH FULLSCAN;
            """,
            _databaseName);

        var connectionString = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var orders = catalog.Find("dbo.Orders")!;
        var regions = catalog.Find("dbo.Regions")!;

        var newOpts = CardinalityModelOptions.New(160);
        var legacyOpts = CardinalityModelOptions.Legacy(110);

        var eqSkewed = new ColumnComparisonPredicate("StatusCode", ComparisonOperator.Equal, 1);
        await AssertParityAsync(
            connectionString,
            "SELECT * FROM dbo.Orders WHERE StatusCode = 1 OPTION (USE HINT('FORCE_DEFAULT_CARDINALITY_ESTIMATION'));",
            FilterCardinalityEstimator.EstimateRows(orders, eqSkewed, newOpts),
            0.05);

        var btwVar = new ColumnBetweenPredicate("Amount", null, null, IsUnknownVariable: true);
        await AssertParityAsync(
            connectionString,
            "DECLARE @a INT = 10, @b INT = 50; SELECT * FROM dbo.Orders WHERE Amount BETWEEN @a AND @b OPTION (USE HINT('FORCE_DEFAULT_CARDINALITY_ESTIMATION'));",
            FilterCardinalityEstimator.EstimateRows(orders, btwVar, newOpts),
            0.02);
        await AssertParityAsync(
            connectionString,
            "DECLARE @a INT = 10, @b INT = 50; SELECT * FROM dbo.Orders WHERE Amount BETWEEN @a AND @b OPTION (USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION'));",
            FilterCardinalityEstimator.EstimateRows(orders, btwVar, legacyOpts),
            0.02);

        var andPred = new AndFilterPredicate([
            new ColumnComparisonPredicate("RegionCode", ComparisonOperator.Equal, 1),
            new ColumnComparisonPredicate("CategoryCode", ComparisonOperator.Equal, 2),
        ]);
        await AssertParityAsync(
            connectionString,
            "SELECT * FROM dbo.Orders WHERE RegionCode = 1 AND CategoryCode = 2 OPTION (USE HINT('FORCE_DEFAULT_CARDINALITY_ESTIMATION'));",
            FilterCardinalityEstimator.EstimateRows(orders, andPred, newOpts),
            0.08);
        await AssertParityAsync(
            connectionString,
            "SELECT * FROM dbo.Orders WHERE RegionCode = 1 AND CategoryCode = 2 OPTION (USE HINT('FORCE_DEFAULT_CARDINALITY_ESTIMATION', 'ASSUME_FULL_INDEPENDENCE_FOR_FILTER_ESTIMATES'));",
            FilterCardinalityEstimator.EstimateRows(orders, andPred, newOpts with { FilterStrategy = FilterCombinationStrategy.Independence }),
            0.08);
        await AssertParityAsync(
            connectionString,
            "SELECT * FROM dbo.Orders WHERE RegionCode = 1 AND CategoryCode = 2 OPTION (USE HINT('FORCE_DEFAULT_CARDINALITY_ESTIMATION', 'ASSUME_MIN_SELECTIVITY_FOR_FILTER_ESTIMATES'));",
            FilterCardinalityEstimator.EstimateRows(orders, andPred, newOpts with { FilterStrategy = FilterCombinationStrategy.MinSelectivity }),
            0.08);
        await AssertParityAsync(
            connectionString,
            "SELECT * FROM dbo.Orders WHERE RegionCode = 1 AND CategoryCode = 2 OPTION (USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION'));",
            FilterCardinalityEstimator.EstimateRows(orders, andPred, legacyOpts),
            0.08);

        var filteredOrdersRows = FilterCardinalityEstimator.EstimateRows(orders, eqSkewed, newOpts);
        var joinPreds = new[] { new JoinPredicate("RegionCode", "RegionCode", ComparisonOperator.Equal) };
        var newJoinEst = JoinCardinalityEstimator.EstimateRows(
            new JoinInput(orders, orders.RowCount!.Value, filteredOrdersRows),
            new JoinInput(regions, regions.RowCount!.Value, regions.RowCount!.Value),
            joinPreds,
            JoinKind.Inner,
            newOpts);
        await AssertParityAsync(
            connectionString,
            "SELECT o.OrderId, r.RegionName FROM dbo.Orders o INNER JOIN dbo.Regions r ON o.RegionCode = r.RegionCode WHERE o.StatusCode = 1 OPTION (USE HINT('FORCE_DEFAULT_CARDINALITY_ESTIMATION'));",
            newJoinEst,
            0.08);

        var groupEst = GroupByAndTopCardinalityEstimator.EstimateGroupBy(
            orders, ["RegionCode", "CategoryCode"], orders.RowCount!.Value, orders.RowCount!.Value, newOpts);
        await AssertParityAsync(
            connectionString,
            "SELECT RegionCode, CategoryCode FROM dbo.Orders GROUP BY RegionCode, CategoryCode OPTION (USE HINT('FORCE_DEFAULT_CARDINALITY_ESTIMATION'));",
            groupEst,
            0.05);

        var groupCorrEst = GroupByAndTopCardinalityEstimator.EstimateGroupBy(
            orders, ["RegionCode", "CategoryCode"], orders.RowCount!.Value, orders.RowCount!.Value, newOpts with { AssumeCorrelatedDistinctValues = true });
        await AssertParityAsync(
            connectionString,
            "SELECT RegionCode, CategoryCode FROM dbo.Orders GROUP BY RegionCode, CategoryCode OPTION (USE HINT('FORCE_DEFAULT_CARDINALITY_ESTIMATION'), QUERYTRACEON 10074);",
            groupCorrEst,
            0.05);

        var topEst = GroupByAndTopCardinalityEstimator.EstimateTop(orders.RowCount!.Value, new TopSpecification(25, null, 0, false), newOpts);
        await AssertParityAsync(
            connectionString,
            "SELECT TOP (25) OrderId FROM dbo.Orders ORDER BY OrderId OPTION (USE HINT('FORCE_DEFAULT_CARDINALITY_ESTIMATION'));",
            topEst,
            0.01);

        var nullOffsetTopEst = GroupByAndTopCardinalityEstimator.EstimateTop(
            orders.RowCount!.Value,
            new TopSpecification(10, null, null, false, IsNullOffset: true),
            newOpts);
        await AssertParityAsync(
            connectionString,
            "DECLARE @off INT = NULL; SELECT OrderId FROM dbo.Orders ORDER BY OrderId OFFSET @off ROWS FETCH NEXT 10 ROWS ONLY OPTION (USE HINT('FORCE_DEFAULT_CARDINALITY_ESTIMATION'));",
            nullOffsetTopEst,
            0.01);

        var scaledCatalog = CatalogStatisticsScaler.ScaleCatalog(catalog, 100.0);
        var scaledOrders = scaledCatalog.Find("dbo.Orders")!;
        var scaledEst = FilterCardinalityEstimator.EstimateRows(scaledOrders, eqSkewed, newOpts);
        Assert.InRange(scaledEst, FilterCardinalityEstimator.EstimateRows(orders, eqSkewed, newOpts) * 99.0, FilterCardinalityEstimator.EstimateRows(orders, eqSkewed, newOpts) * 101.0);
    }

    [Fact]
    public async Task AscendingKeyOutOfBoundsEstimates_MatchSqlServer2025Showplan()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.Events (
                EventId INT NOT NULL PRIMARY KEY CLUSTERED,
                EventSeq INT NOT NULL,
                Payload CHAR(40) NOT NULL DEFAULT ('x')
            );
            GO
            WITH N AS (
                SELECT TOP (2000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT INTO dbo.Events (EventId, EventSeq)
            SELECT n, ((n - 1) / 4) + 1 FROM N;
            GO
            CREATE STATISTICS ST_Events_Seq ON dbo.Events (EventSeq) WITH FULLSCAN;
            GO
            WITH M AS (
                SELECT TOP (400) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects
            )
            INSERT INTO dbo.Events (EventId, EventSeq)
            SELECT 2000 + n, 500 + ((n - 1) / 4) + 1 FROM M;
            """,
            _databaseName);

        var connectionString = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var events = catalog.Find("dbo.Events")!;

        var newOpts = CardinalityModelOptions.New(160);
        var legacyOpts = CardinalityModelOptions.Legacy(110);

        var oobEq = new ColumnComparisonPredicate("EventSeq", ComparisonOperator.Equal, 550);
        await AssertParityAsync(
            connectionString,
            "SELECT EventId FROM dbo.Events WHERE EventSeq = 550 OPTION (USE HINT('FORCE_DEFAULT_CARDINALITY_ESTIMATION'));",
            FilterCardinalityEstimator.EstimateRows(events, oobEq, newOpts),
            0.05);
        await AssertParityAsync(
            connectionString,
            "SELECT EventId FROM dbo.Events WHERE EventSeq = 550 OPTION (USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION'));",
            FilterCardinalityEstimator.EstimateRows(events, oobEq, legacyOpts),
            0.05);

        var oobGt = new ColumnComparisonPredicate("EventSeq", ComparisonOperator.GreaterThan, 550);
        await AssertParityAsync(
            connectionString,
            "SELECT EventId FROM dbo.Events WHERE EventSeq > 550 OPTION (USE HINT('FORCE_DEFAULT_CARDINALITY_ESTIMATION'));",
            FilterCardinalityEstimator.EstimateRows(events, oobGt, newOpts),
            0.05);
        await AssertParityAsync(
            connectionString,
            "SELECT EventId FROM dbo.Events WHERE EventSeq > 550 OPTION (USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION'));",
            FilterCardinalityEstimator.EstimateRows(events, oobGt, legacyOpts),
            0.05);
    }

    internal static async Task AssertParityAsync(
        string connectionString,
        string sql,
        double ourEstimate,
        double relativeTolerance)
    {
        var serverEstimate = await GetShowplanStatementEstimateRowsAsync(connectionString, sql);
        var diff = Math.Abs(ourEstimate - serverEstimate);
        var allowed = Math.Max(1.5, serverEstimate * relativeTolerance);
        Assert.True(
            diff <= allowed,
            $"Estimate mismatch for '{sql}': SilentScan={ourEstimate:F4}, SQLServer={serverEstimate:F4}, diff={diff:F4} > allowed={allowed:F4}");
    }

    [Fact]
    public async Task FreshStatsOutOfBounds_AndStrictGreaterThanMax_MatchSqlServer2025()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.FreshSeq (
                Id INT NOT NULL PRIMARY KEY CLUSTERED,
                SeqKey INT NOT NULL
            );
            GO
            CREATE NONCLUSTERED INDEX IX_FreshSeq_SeqKey ON dbo.FreshSeq (SeqKey);
            GO
            WITH N AS (
                SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT INTO dbo.FreshSeq (Id, SeqKey)
            SELECT n, ((n - 1) % 100) + 1 FROM N;
            GO
            UPDATE STATISTICS dbo.FreshSeq WITH FULLSCAN;
            GO
            WITH M AS (
                SELECT TOP (500) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects
            )
            INSERT INTO dbo.FreshSeq (Id, SeqKey)
            SELECT 10000 + n, 100 + n FROM M;
            """,
            _databaseName);

        var connectionString = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var table = catalog.Find("dbo.FreshSeq")!;
        var newOpts = CardinalityModelOptions.New(160);

        await AssertParityAsync(
            connectionString,
            "SELECT Id FROM dbo.FreshSeq WHERE SeqKey > 100;",
            FilterCardinalityEstimator.EstimateRows(table, new ColumnComparisonPredicate("SeqKey", ComparisonOperator.GreaterThan, 100), newOpts),
            0.15);
    }

    [Fact]
    public async Task FilteredStats130_AndNotInNulls_MatchSqlServer2025()
    {
        await new ScriptDeployer(Options).DeployAsync(
            $"""
            ALTER DATABASE [{_databaseName}] SET COMPATIBILITY_LEVEL = 130;
            GO
            CREATE TABLE dbo.FiltOrders (
                Id INT NOT NULL PRIMARY KEY CLUSTERED,
                Cat INT NOT NULL,
                Sub INT NOT NULL,
                Tag INT NULL
            );
            GO
            WITH N AS (
                SELECT TOP (2000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT INTO dbo.FiltOrders (Id, Cat, Sub, Tag)
            SELECT n,
                   CASE WHEN n <= 200 THEN 1 ELSE 2 END,
                   CASE WHEN n <= 200 THEN (n % 2) + 1 ELSE (n % 100) + 1 END,
                   CASE WHEN n <= 1000 THEN NULL ELSE n % 10 END
            FROM N;
            GO
            CREATE STATISTICS ST_Cat ON dbo.FiltOrders (Cat) WITH FULLSCAN;
            CREATE STATISTICS ST_Filt_Sub_Cat1 ON dbo.FiltOrders (Sub) WHERE Cat = 1 WITH FULLSCAN;
            CREATE STATISTICS ST_Tag ON dbo.FiltOrders (Tag) WITH FULLSCAN;
            """,
            _databaseName);

        var connectionString = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var table = catalog.Find("dbo.FiltOrders")!;
        var opts130 = CardinalityModelOptions.New(130);

        await AssertParityAsync(
            connectionString,
            "SELECT Id FROM dbo.FiltOrders WHERE Cat = 1 AND Sub = 1;",
            FilterCardinalityEstimator.EstimateRows(
                table,
                new AndFilterPredicate(
                [
                    new ColumnComparisonPredicate("Cat", ComparisonOperator.Equal, 1),
                    new ColumnComparisonPredicate("Sub", ComparisonOperator.Equal, 1)
                ]),
                opts130),
            0.20);

        await AssertParityAsync(
            connectionString,
            "SELECT Id FROM dbo.FiltOrders WHERE Tag NOT IN (1, 2);",
            FilterCardinalityEstimator.EstimateRows(
                table,
                new ColumnInListPredicate("Tag", [1, 2], IsNot: true),
                opts130),
            0.20);

        await AssertParityAsync(
            connectionString,
            "DECLARE @t INT = 1; SELECT Id FROM dbo.FiltOrders WHERE Tag = @t;",
            FilterCardinalityEstimator.EstimateRows(
                table,
                new ColumnComparisonPredicate("Tag", ComparisonOperator.Equal, null, IsUnknownVariable: true),
                opts130),
            0.20);

        var opts160 = CardinalityModelOptions.New(160);
        await AssertParityAsync(
            connectionString,
            "DECLARE @t INT = 1; SELECT Id FROM dbo.FiltOrders WHERE Tag = @t OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_160'));",
            FilterCardinalityEstimator.EstimateRows(
                table,
                new ColumnComparisonPredicate("Tag", ComparisonOperator.Equal, null, IsUnknownVariable: true),
                opts160),
            0.20);

        await AssertParityAsync(
            connectionString,
            "SELECT Id FROM dbo.FiltOrders WHERE Tag IS DISTINCT FROM 1 OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_160'));",
            FilterCardinalityEstimator.EstimateRows(
                table,
                new ColumnComparisonPredicate("Tag", ComparisonOperator.NotEqual, 1, IsDistinctFrom: true),
                opts160),
            0.20);

        await AssertParityAsync(
            connectionString,
            "DECLARE @x INT = 1, @y INT = 2; SELECT Id FROM dbo.FiltOrders WHERE Tag NOT IN (@x, @y) OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_160'));",
            FilterCardinalityEstimator.EstimateRows(
                table,
                new ColumnInListPredicate("Tag", [null, null], IsNot: true, HasUnknownVariables: true),
                opts160),
            0.10);
    }

    [Fact]
    public async Task Unit6b_HeavyHitterJoin_Rollup_AndBetweenWithoutStats_MatchSqlServer2025()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.U6bLeft (K INT NOT NULL, A INT NOT NULL, B INT NOT NULL);
            CREATE TABLE dbo.U6bRight (K INT NOT NULL, A INT NOT NULL);
            GO
            WITH N AS (SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT INTO dbo.U6bLeft SELECT CASE WHEN n <= 500 THEN 1 ELSE (n % 50) + 2 END, n % 10, n % 20 FROM N;
            WITH N AS (SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT INTO dbo.U6bRight SELECT CASE WHEN n <= 500 THEN 1 ELSE (n % 50) + 2 END, n % 10 FROM N;
            GO
            CREATE STATISTICS ST_U6bL_K ON dbo.U6bLeft (K) WITH FULLSCAN;
            CREATE STATISTICS ST_U6bL_A ON dbo.U6bLeft (A) WITH FULLSCAN;
            CREATE STATISTICS ST_U6bL_B ON dbo.U6bLeft (B) WITH FULLSCAN;
            CREATE STATISTICS ST_U6bR_K ON dbo.U6bRight (K) WITH FULLSCAN;
            """,
            _databaseName);

        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var opts = CardinalityModelOptions.New(170) with { UseFineHistogramJoinAlignment = false };

        const string heavyJoinSql = "SELECT l.K, r.K FROM dbo.U6bLeft l INNER JOIN dbo.U6bRight r ON l.K = r.K OPTION (RECOMPILE);";
        var serverHeavyRows = await GetShowplanStatementEstimateRowsAsync(connStr, heavyJoinSql);
        var boundJoin = SqlAlgebrizer.Bind(Assert.IsType<Microsoft.SqlServer.TransactSql.ScriptDom.SelectStatement>(((Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript)SqlScriptParser.ParseText("j.sql", heavyJoinSql).Fragment!).Batches[0].Statements[0]), catalog);
        var relJoin = Assert.IsType<RelJoin>(((RelProject)boundJoin.Root).Child);
        var lGet = (RelGet)relJoin.Left;
        var rGet = (RelGet)relJoin.Right;
        var (ourHeavyRows, _) = JoinCeCalculator.EstimateJoin(
            EngineStatsState.FromTable(lGet.Table, lGet.ColumnBindings, boundJoin.ColRefs, catalog, opts),
            EngineStatsState.FromTable(rGet.Table, rGet.ColumnBindings, boundJoin.ColRefs, catalog, opts),
            relJoin,
            boundJoin.ColRefs,
            opts);
        Assert.InRange(serverHeavyRows, 240_000.0, 270_000.0);
        Assert.InRange(ourHeavyRows, serverHeavyRows * 0.90, serverHeavyRows * 1.10);

        const string rollupSql = "SELECT A, B, COUNT(*) AS c FROM dbo.U6bLeft GROUP BY ROLLUP (A, B);";
        var serverRollupRows = await GetShowplanStatementEstimateRowsAsync(connStr, rollupSql);
        var boundRollup = SqlAlgebrizer.Bind(Assert.IsType<Microsoft.SqlServer.TransactSql.ScriptDom.SelectStatement>(((Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript)SqlScriptParser.ParseText("r.sql", rollupSql).Fragment!).Batches[0].Statements[0]), catalog);
        RelGroupBy? gb = null;
        RelOp cur = boundRollup.Root;
        while (gb is null && cur is RelProject p)
        {
            gb = p.Child as RelGroupBy;
            cur = p.Child;
        }

        Assert.NotNull(gb);
        var (ourRollupRows, _) = GroupByAndSetOpCeCalculator.EstimateGroupBy(
            EngineStatsState.FromTable(lGet.Table, lGet.ColumnBindings, boundRollup.ColRefs, catalog, opts),
            gb!.GroupByCols,
            gb.HasGroupingSets,
            opts,
            gb.GroupingSets);
        Assert.InRange(ourRollupRows, serverRollupRows * 0.85, serverRollupRows * 1.15);

        const string btwSql = "DECLARE @lo INT = 1, @hi INT = 2; SELECT A FROM dbo.U6bLeft WHERE A BETWEEN @lo AND @hi;";
        var serverBtwRows = await GetShowplanStatementEstimateRowsAsync(connStr, btwSql);
        var parsedBtw = SqlScriptParser.ParseText("b.sql", btwSql);
        var boundBtw = SqlAlgebrizer.Bind(Assert.IsType<Microsoft.SqlServer.TransactSql.ScriptDom.SelectStatement>(((Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript)parsedBtw.Fragment!).Batches[0].Statements[1]), catalog);
        var selOp = (RelSelect)((RelProject)boundBtw.Root).Child;
        var btwGet = (RelGet)selOp.Child;
        var (ourBtwRows, _) = SingleTableCeCalculator.EstimateSelect(
            EngineStatsState.FromTable(btwGet.Table, btwGet.ColumnBindings, boundBtw.ColRefs, catalog, opts),
            selOp.Predicate,
            boundBtw.ColRefs,
            opts);
        Assert.InRange(serverBtwRows, 160.0, 168.0);
        Assert.InRange(ourBtwRows, serverBtwRows * 0.90, serverBtwRows * 1.10);
    }

    [Fact]
    public async Task FilterThenGroupByOnSkewedColumn_MatchesSqlServer2025()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.FgbSkew (Id INT NOT NULL PRIMARY KEY CLUSTERED, A INT NOT NULL, C INT NOT NULL);
            GO
            WITH N AS (SELECT TOP (40000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT INTO dbo.FgbSkew
            SELECT n,
                   (n * 7) % 40000,
                   CASE WHEN n % 10 < 5 THEN n % 5
                        WHEN n % 10 < 8 THEN 5 + n % 50
                        ELSE 100 + (n * 7919) % 6000 END
            FROM N;
            GO
            CREATE STATISTICS ST_FgbSkew_A ON dbo.FgbSkew (A) WITH FULLSCAN;
            CREATE STATISTICS ST_FgbSkew_C ON dbo.FgbSkew (C) WITH FULLSCAN;
            """,
            _databaseName);

        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var opts = CardinalityModelOptions.New(170);

        const string sql = "SELECT C FROM dbo.FgbSkew WHERE A < 8000 GROUP BY C OPTION (RECOMPILE);";
        var serverRows = await GetShowplanStatementEstimateRowsAsync(connStr, sql);
        var bound = SqlAlgebrizer.Bind(Assert.IsType<Microsoft.SqlServer.TransactSql.ScriptDom.SelectStatement>(((Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript)SqlScriptParser.ParseText("fg.sql", sql).Fragment!).Batches[0].Statements[0]), catalog);
        RelGroupBy? gb = null;
        RelOp cur = bound.Root;
        while (gb is null && cur is RelProject p)
        {
            gb = p.Child as RelGroupBy;
            cur = p.Child;
        }

        Assert.NotNull(gb);
        var sel = Assert.IsType<RelSelect>(gb!.Child);
        var get = Assert.IsType<RelGet>(sel.Child);
        var (_, filtered) = SingleTableCeCalculator.EstimateSelect(
            EngineStatsState.FromTable(get.Table, get.ColumnBindings, bound.ColRefs, catalog, opts),
            sel.Predicate,
            bound.ColRefs,
            opts);
        var (ourRows, _) = GroupByAndSetOpCeCalculator.EstimateGroupBy(filtered, gb.GroupByCols, gb.HasGroupingSets, opts);
        Assert.InRange(ourRows, serverRows * 0.97, serverRows * 1.03);
    }

    internal static async Task<double> GetShowplanStatementEstimateRowsAsync(string connectionString, string sql)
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
            var stmt = doc.Descendants(ns + "StmtSimple")
                .Last(e => e.Attribute("StatementEstRows") is not null);
            return double.Parse(stmt.Attribute("StatementEstRows")!.Value, CultureInfo.InvariantCulture);
        }
        finally
        {
            await using var offCmd = connection.CreateCommand();
            offCmd.CommandText = "SET SHOWPLAN_XML OFF;";
            await offCmd.ExecuteNonQueryAsync();
        }
    }
}
