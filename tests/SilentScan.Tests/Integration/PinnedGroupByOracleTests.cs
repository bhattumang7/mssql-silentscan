using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class PinnedGroupByOracleTests : IAsyncLifetime
{
    private const double ShowplanRelativePrecision = 2e-5;
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;
    private readonly string _databaseName = $"PinnedGb_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);
        await new ScriptDeployer(Options).DeployAsync("""
            CREATE TABLE dbo.PgT (K INT NOT NULL, N INT NULL, V INT NOT NULL);
            CREATE TABLE dbo.PgU (K INT NOT NULL PRIMARY KEY, W INT NOT NULL);
            GO
            INSERT dbo.PgT SELECT n % 50, CASE WHEN n % 7 = 0 THEN NULL ELSE n % 20 END, n % 9 FROM (SELECT TOP (3000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) t;
            INSERT dbo.PgU SELECT n, n % 5 FROM (SELECT TOP (60) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) - 1 AS n FROM sys.all_objects) t;
            GO
            CREATE STATISTICS S_PgT_K ON dbo.PgT (K) WITH FULLSCAN;
            CREATE STATISTICS S_PgT_N ON dbo.PgT (N) WITH FULLSCAN;
            CREATE STATISTICS S_PgT_V ON dbo.PgT (V) WITH FULLSCAN;
            CREATE STATISTICS S_PgU_W ON dbo.PgU (W) WITH FULLSCAN;
            """, _databaseName);
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    [Theory]
    [InlineData("SELECT K FROM dbo.PgT WHERE K = 5 GROUP BY K")]
    [InlineData("SELECT K FROM dbo.PgT WHERE K IN (5) GROUP BY K")]
    [InlineData("SELECT K FROM dbo.PgT WHERE K BETWEEN 5 AND 5 GROUP BY K")]
    [InlineData("SELECT K FROM dbo.PgT WHERE K >= 5 AND K <= 5 GROUP BY K")]
    [InlineData("SELECT N FROM dbo.PgT WHERE N IS NULL GROUP BY N")]
    [InlineData("SELECT K, N FROM dbo.PgT WHERE K = 5 AND N IS NULL GROUP BY K, N")]
    [InlineData("SELECT K, N FROM dbo.PgT WHERE K IN (5) AND N BETWEEN 3 AND 3 GROUP BY K, N")]
    [InlineData("SELECT K, V FROM dbo.PgT WHERE K = 5 GROUP BY K, V")]
    [InlineData("SELECT K FROM dbo.PgT WHERE K IN (5, 6) GROUP BY K")]
    [InlineData("SELECT u.K FROM dbo.PgU u JOIN (SELECT N FROM dbo.PgT WHERE N IS NULL GROUP BY N) g ON g.N = u.W")]
    public async Task GroupByOverPinnedColumnsMatchesServer(string sql)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var server = await JoinEstimateParityOracleTests.ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE, USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_170'));");
        double ours;
        try
        {
            ours = JoinEstimateParityOracleTests.OurJoinRows(sql, catalog, CardinalityModelOptions.New(170));
        }
        catch (InvalidOperationException e)
        {
            Assert.Fail($"{sql} server={server} declined: {e.Message}");
            return;
        }

        Assert.True(
            ours >= server * (1.0 - ShowplanRelativePrecision) - 1e-6 && ours <= server * (1.0 + ShowplanRelativePrecision) + 1e-6,
            $"{sql} server={server} ours={ours}");
    }
}
