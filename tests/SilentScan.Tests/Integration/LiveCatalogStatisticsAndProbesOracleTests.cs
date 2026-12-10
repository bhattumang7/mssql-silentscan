using System.Globalization;
using Microsoft.Data.SqlClient;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class LiveCatalogStatisticsAndProbesOracleTests : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private readonly string _databaseName = $"{nameof(LiveCatalogStatisticsAndProbesOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync() => await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    [Fact]
    public async Task ReadAsync_LoadsHistogramsPropertiesDensityVectorsPageCountsAndServerConfig()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.Sales (
                SaleId INT NOT NULL PRIMARY KEY CLUSTERED,
                CategoryId INT NOT NULL,
                StatusCode INT NOT NULL,
                Payload CHAR(120) NOT NULL DEFAULT ('x')
            );
            GO
            CREATE NONCLUSTERED INDEX IX_Sales_CatStatus ON dbo.Sales (CategoryId, StatusCode);
            GO
            WITH N AS (
                SELECT TOP (500) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT INTO dbo.Sales (SaleId, CategoryId, StatusCode)
            SELECT n,
                   CASE WHEN n <= 350 THEN 1 ELSE (n % 10) + 2 END,
                   n % 4
            FROM N;
            GO
            UPDATE STATISTICS dbo.Sales WITH FULLSCAN;
            """,
            _databaseName);

        var catalog = await new LiveCatalogReader(Options.BuildConnectionString(_databaseName)).ReadAsync();

        Assert.NotNull(catalog.ServerOptimizerConfig);
        Assert.True(catalog.ServerOptimizerConfig!.CpuCount > 0);
        Assert.True(catalog.ServerOptimizerConfig.CostThresholdForParallelism >= 0);
        Assert.True(catalog.ServerOptimizerConfig.MaxServerMemoryMb > 0);

        var table = catalog.Find("dbo.Sales");
        Assert.NotNull(table);
        Assert.Equal(500L, table!.RowCount);
        Assert.True(table.DataPageCount > 0);

        var pk = Assert.Single(table.Indexes, i => i.IsClustered);
        var nci = Assert.Single(table.Indexes, i => i.Name == "IX_Sales_CatStatus");
        Assert.True(pk.PageCount > 0);
        Assert.True(nci.PageCount > 0);

        var stat = Assert.Single(table.EffectiveStatistics, s => s.Name == "IX_Sales_CatStatus");
        Assert.NotNull(stat.Properties);
        Assert.Equal(500L, stat.Properties!.Rows);
        Assert.True(stat.Properties.Steps > 0);
        Assert.Equal(stat.Properties.Steps, stat.HistogramSteps.Count);

        var totalHistogramRows = stat.HistogramSteps.Sum(h => h.RangeRows + h.EqualRows);
        Assert.InRange(totalHistogramRows, 499.0, 501.0);

        Assert.Contains(stat.DensityVector, d => d.Columns.Count == 1 && d.Columns[0] == "CategoryId" && d.AllDensity > 0);
        Assert.Contains(stat.DensityVector, d => d.Columns.Count == 2 && d.Columns[0] == "CategoryId" && d.Columns[1] == "StatusCode" && d.AllDensity > 0);
    }

    [Fact]
    public async Task SampleDataStatisticsReader_ProbesCorrelationJoinContainmentAndAscendingKey()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.Countries (
                CountryCode INT NOT NULL PRIMARY KEY CLUSTERED
            );
            GO
            CREATE TABLE dbo.Orders (
                OrderId INT NOT NULL PRIMARY KEY CLUSTERED,
                CountryCode INT NOT NULL,
                CurrencyCode INT NOT NULL,
                BucketCode INT NOT NULL
            );
            GO
            INSERT INTO dbo.Countries (CountryCode) VALUES (1), (2), (3), (4), (5);
            GO
            WITH N AS (
                SELECT TOP (200) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT INTO dbo.Orders (OrderId, CountryCode, CurrencyCode, BucketCode)
            SELECT n,
                   ((n - 1) % 5) + 1,
                   ((n - 1) % 5) + 1,
                   (((n - 1) / 5) % 5) + 1
            FROM N;
            GO
            UPDATE STATISTICS dbo.Orders WITH FULLSCAN, NORECOMPUTE;
            """,
            _databaseName);

        var connectionString = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var orders = catalog.Find("dbo.Orders")!;
        var countries = catalog.Find("dbo.Countries")!;

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();

        var correlated = await SampleDataStatisticsReader.ProbeColumnCorrelationAsync(
            connection, orders, ["CountryCode", "CurrencyCode"]);
        Assert.NotNull(correlated);
        Assert.Equal(200L, correlated!.TotalRows);
        Assert.Equal(5L, correlated.JointDistinctCount);
        Assert.InRange(correlated.CorrelationRatio, 4.9, 5.1);

        var independent = await SampleDataStatisticsReader.ProbeColumnCorrelationAsync(
            connection, orders, ["CountryCode", "BucketCode"]);
        Assert.NotNull(independent);
        Assert.Equal(25L, independent!.JointDistinctCount);
        Assert.InRange(independent.CorrelationRatio, 0.99, 1.01);

        var joinProbe = await SampleDataStatisticsReader.ProbeJoinContainmentAsync(
            connection, orders, "CountryCode", countries, "CountryCode", minimumSampleRows: 5);
        Assert.NotNull(joinProbe);
        Assert.Equal(200L, joinProbe!.LeftRows);
        Assert.Equal(5L, joinProbe.RightRows);
        Assert.Equal(200L, joinProbe.JoinRows);

        await using (var insertCmd = connection.CreateCommand())
        {
            insertCmd.CommandText = """
                WITH N AS (
                    SELECT TOP (50) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) + 200 AS n
                    FROM sys.all_objects
                )
                INSERT INTO dbo.Orders (OrderId, CountryCode, CurrencyCode, BucketCode)
                SELECT n, 1, 1, 1 FROM N;
                """;
            await insertCmd.ExecuteNonQueryAsync();
        }

        var ascending = await SampleDataStatisticsReader.ProbeAscendingKeyAsync(
            connection, orders, "OrderId");
        Assert.True(ascending.ExceedsHistogramMax);
        Assert.Equal(250, Convert.ToInt32(ascending.ActualMaxValue, CultureInfo.InvariantCulture));
        Assert.Equal(200, Convert.ToInt32(ascending.HistogramMaxValue, CultureInfo.InvariantCulture));
        Assert.Equal(50L, ascending.RowsAboveHistogramMax);
    }

    [Fact]
    public async Task LiveCatalogReader_ReadsVectorDimension_TextCollation_AndCorrelationNullFraction()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.Commit5Types (
                Id INT NOT NULL PRIMARY KEY,
                LegacyTxt TEXT COLLATE Latin1_General_BIN2 NULL,
                Emb VECTOR(4) NULL,
                CatA INT NULL,
                CatB INT NULL
            );
            GO
            WITH N AS (
                SELECT TOP (200) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects
            )
            INSERT INTO dbo.Commit5Types (Id, CatA, CatB)
            SELECT n,
                   CASE WHEN n <= 100 THEN NULL ELSE ((n - 1) % 5) + 1 END,
                   CASE WHEN n <= 100 THEN NULL ELSE ((n - 1) % 5) + 1 END
            FROM N;
            """,
            _databaseName);

        var connectionString = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var tbl = catalog.Find("dbo.Commit5Types")!;

        var txtCol = tbl.FindColumn("LegacyTxt")!;
        Assert.NotNull(txtCol.Type?.Collation);
        Assert.Equal("Latin1_General_BIN2", txtCol.Type!.Collation!.Name);

        var embCol = tbl.FindColumn("Emb")!;
        Assert.Equal(SilentScan.Core.TypeInference.SqlTypeCategory.Vector, embCol.Type?.Category);
        Assert.Equal(4, embCol.Type?.Length);

        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        var probe = await SampleDataStatisticsReader.ProbeColumnCorrelationAsync(connection, tbl, ["CatA", "CatB"]);
        Assert.NotNull(probe);
        Assert.InRange(probe!.EmpiricalJointSelectivity, 0.09, 0.11);
    }

    [Fact]
    public async Task ProbeSampledTable_RepeatableSampleClauseAndExtrapolationWorkOnLiveSqlServer()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.SampleL (
                Id INT NOT NULL PRIMARY KEY CLUSTERED,
                K INT NOT NULL,
                G INT NOT NULL
            );
            CREATE TABLE dbo.SampleR (
                Id INT NOT NULL PRIMARY KEY CLUSTERED,
                K INT NOT NULL
            );
            GO
            WITH N AS (
                SELECT TOP (500) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT INTO dbo.SampleL (Id, K, G)
            SELECT n, n % 50, n % 50 FROM N;
            WITH N AS (
                SELECT TOP (500) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT INTO dbo.SampleR (Id, K)
            SELECT n, n % 50 FROM N;
            """,
            _databaseName);

        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var leftOrig = catalog.Find("dbo.SampleL")!;
        var rightOrig = catalog.Find("dbo.SampleR")!;
        var leftLarge = leftOrig with { RowCount = 200_000 };
        var rightLarge = rightOrig with { RowCount = 200_000 };

        await using var conn = new SqlConnection(connStr);
        await conn.OpenAsync();

        var corr = await SampleDataStatisticsReader.ProbeColumnCorrelationAsync(conn, leftLarge, ["K", "G"]);
        Assert.NotNull(corr);
        Assert.True(corr!.TotalRows > 0);

        var join = await SampleDataStatisticsReader.ProbeJoinContainmentAsync(conn, leftLarge, "K", rightLarge, "K");
        Assert.NotNull(join);
        Assert.True(join!.JoinRows > 0);

        var largeCatalog = new SilentScan.Core.Catalog.DatabaseCatalog { CompatibilityLevel = catalog.CompatibilityLevel };
        largeCatalog.AddOrReplace(leftLarge);
        largeCatalog.AddOrReplace(rightLarge);
        var parsed = SilentScan.Core.Parsing.SqlScriptParser.ParseText(
            "probe.sql",
            "SELECT l.Id FROM dbo.SampleL l INNER JOIN dbo.SampleR r ON l.K = r.K;");
        var empirical = await EmpiricalWorkloadProbeCollector.CollectAsync(connStr, [parsed], largeCatalog);
        var joinKey = SilentScan.Core.Optimizer.Migration.EmpiricalCardinalityContext.JoinKey("dbo.SampleL", "K", "dbo.SampleR", "K");
        Assert.NotNull(empirical.JoinRowOverrides);
        Assert.True(empirical.JoinRowOverrides!.TryGetValue(joinKey, out var extrapolatedJoinRows));
        Assert.True(extrapolatedJoinRows > join.JoinRows * 10);
    }

    [Fact]
    public async Task ReadAsync_AliasTypedSequencePartitionAndMultiPredicateSecurityPolicy_ResolveAccurately()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TYPE dbo.AliasBigId FROM BIGINT NOT NULL;
            GO
            CREATE SEQUENCE dbo.SeqAlias AS dbo.AliasBigId START WITH 1 INCREMENT BY 1;
            GO
            CREATE PARTITION FUNCTION PF_Alias (BIGINT) AS RANGE RIGHT FOR VALUES (100, 200);
            CREATE PARTITION SCHEME PS_Alias AS PARTITION PF_Alias ALL TO ([PRIMARY]);
            GO
            CREATE TABLE dbo.SecA (Id INT NOT NULL PRIMARY KEY, TenantId INT NOT NULL);
            CREATE TABLE dbo.SecB (Id INT NOT NULL PRIMARY KEY, OrgId INT NOT NULL);
            GO
            CREATE FUNCTION dbo.fn_FilterSecA (@TenantId INT) RETURNS TABLE WITH SCHEMABINDING AS RETURN SELECT 1 AS ok WHERE @TenantId = 1;
            GO
            CREATE FUNCTION dbo.fn_FilterSecB (@OrgId INT) RETURNS TABLE WITH SCHEMABINDING AS RETURN SELECT 1 AS ok WHERE @OrgId = 2;
            GO
            CREATE SECURITY POLICY dbo.MultiPredicatePolicy
                ADD FILTER PREDICATE dbo.fn_FilterSecA(TenantId) ON dbo.SecA,
                ADD FILTER PREDICATE dbo.fn_FilterSecB(OrgId) ON dbo.SecB
            WITH (STATE = ON);
            """,
            _databaseName);

        var catalog = await new LiveCatalogReader(Options.BuildConnectionString(_databaseName)).ReadAsync();

        Assert.True(catalog.TryGetSequenceType("dbo.SeqAlias", out var seqType));
        Assert.Equal(SilentScan.Core.TypeInference.SqlTypeCategory.BigInt, seqType.Category);

        Assert.True(catalog.TryGetPartitionFunctionSignature("PS_Alias", out var pfSig));
        Assert.Equal("bigint", pfSig.ParameterTypeName, ignoreCase: true);

        var secA = Assert.Single(catalog.SecurityPredicates, p => p.TargetTableQualifiedName == "dbo.SecA");
        var secB = Assert.Single(catalog.SecurityPredicates, p => p.TargetTableQualifiedName == "dbo.SecB");
        Assert.Contains("fn_FilterSecA", secA.PredicateFunctionDefinition, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("fn_FilterSecB", secB.PredicateFunctionDefinition, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReadAsync_TableTypeIndexesAndColumnFlags_ArePopulatedFromLiveSqlServer()
    {
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TYPE dbo.TvpWithIndexes AS TABLE (
                Id INT IDENTITY(1, 1) PRIMARY KEY CLUSTERED,
                Code VARCHAR(20) NOT NULL,
                Qty INT NOT NULL,
                Total AS (Qty * 2) PERSISTED,
                INDEX IX_TvpCode (Code)
            );
            """,
            _databaseName);

        var catalog = await new LiveCatalogReader(Options.BuildConnectionString(_databaseName)).ReadAsync();
        var tvp = catalog.Find("dbo.TvpWithIndexes");
        Assert.NotNull(tvp);
        Assert.Equal(2, tvp!.Indexes.Count);
        Assert.Contains(tvp.Indexes, i => i.Kind == SilentScan.Core.Catalog.CatalogIndexKind.PrimaryKey && i.KeyColumns.SequenceEqual(["Id"]));
        Assert.Contains(tvp.Indexes, i => i.Name == "IX_TvpCode" && i.KeyColumns.SequenceEqual(["Code"]));
        Assert.True(tvp.FindColumn("Id")!.IsIdentity);
        Assert.True(tvp.FindColumn("Total")!.IsComputed);
        Assert.True(tvp.FindColumn("Total")!.IsPersisted);
    }
}
