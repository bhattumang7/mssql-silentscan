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
}
