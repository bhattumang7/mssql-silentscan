using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

public sealed class FilteredStatisticsJoinDatabase : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private readonly string _databaseName = $"{nameof(FilteredStatisticsJoinOracleTests)}_{Guid.NewGuid():N}";

    public string ConnectionString => Options.BuildConnectionString(_databaseName);

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);
        await new ScriptDeployer(Options).DeployAsync(
            """
            ALTER DATABASE CURRENT SET AUTO_UPDATE_STATISTICS OFF;
            ALTER DATABASE CURRENT SET AUTO_CREATE_STATISTICS OFF;
            GO
            CREATE TABLE dbo.A (Cat INT NOT NULL, K INT NOT NULL, Other INT NOT NULL);
            INSERT dbo.A SELECT n % 5, CASE WHEN n % 5 = 0 THEN (n / 5) % 10 ELSE (n / 5) % 100 END, (n / 5) % 4
            FROM (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) x;
            CREATE TABLE dbo.B (K INT NOT NULL, V INT NOT NULL);
            INSERT dbo.B SELECT CASE WHEN n < 100 THEN n % 10 ELSE n - 90 END, n % 4
            FROM (SELECT TOP (190) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS n FROM sys.all_objects) x;
            CREATE STATISTICS ST_A_Cat ON dbo.A (Cat) WITH FULLSCAN;
            CREATE STATISTICS ST_A_K ON dbo.A (K) WITH FULLSCAN;
            CREATE STATISTICS ST_A_Other ON dbo.A (Other) WITH FULLSCAN;
            CREATE STATISTICS ST_A_KF ON dbo.A (K) WHERE Cat = 0 WITH FULLSCAN;
            CREATE STATISTICS ST_B_K ON dbo.B (K) WITH FULLSCAN;
            CREATE STATISTICS ST_B_V ON dbo.B (V) WITH FULLSCAN;
            GO
            """,
            _databaseName);
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);
}

[Trait("Category", "Oracle")]
public sealed class FilteredStatisticsJoinOracleTests(FilteredStatisticsJoinDatabase database)
    : IClassFixture<FilteredStatisticsJoinDatabase>
{
    private const double RelativePrecision = 2e-5;

    [Theory]
    [InlineData("SELECT 1 AS c FROM dbo.A a INNER JOIN dbo.B b ON a.K = b.K WHERE a.Cat = 0")]
    [InlineData("SELECT 1 AS c FROM dbo.B b WHERE EXISTS (SELECT 1 FROM dbo.A a WHERE a.K = b.K AND a.Cat = 0)")]
    [InlineData("SELECT 1 AS c FROM dbo.A a LEFT JOIN dbo.B b ON a.K = b.K WHERE a.Cat = 0")]
    [InlineData("SELECT 1 AS c FROM dbo.B b LEFT JOIN (SELECT a.K FROM dbo.A a WHERE a.Cat = 0) a ON a.K = b.K")]
    [InlineData("SELECT 1 AS c FROM dbo.A a INNER JOIN dbo.B b ON a.Other = b.V WHERE a.Cat = 0")]
    [InlineData("SELECT 1 AS c FROM dbo.A a INNER JOIN dbo.B b ON a.K = b.K WHERE a.Cat = 0 AND a.K < 5")]
    [InlineData("SELECT 1 AS c FROM dbo.A a INNER JOIN dbo.B b ON a.K = b.K WHERE a.Cat = 0 AND a.Other = 1")]
    [InlineData("SELECT 1 AS c FROM dbo.A a INNER JOIN dbo.B b ON a.K = b.K WHERE a.Cat = 0 AND a.K = 3")]
    public async Task JoinsAboveAFilteredStatisticMatchServer(string sql)
    {
        var connStr = database.ConnectionString;
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        foreach (var (hint, options) in new[]
        {
            ("RECOMPILE", CardinalityModelOptions.From(catalog)),
            ("RECOMPILE, USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION')", CardinalityModelOptions.Legacy()),
        })
        {
            var query = $"{sql} OPTION ({hint});";
            var server = await JoinEstimateParityOracleTests.ServerRowsAsync(connStr, query);
            var ours = JoinEstimateParityOracleTests.OurJoinRows(sql, catalog, options);

            Assert.True(
                Math.Abs(ours - server) <= (server * RelativePrecision) + 0.01,
                $"{query} server {server} ours {ours}");
        }
    }
}
