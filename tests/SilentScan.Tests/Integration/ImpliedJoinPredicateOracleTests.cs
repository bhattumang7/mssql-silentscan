using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class ImpliedJoinPredicateOracleTests : IAsyncLifetime
{
    private const double ShowplanRelativePrecision = 2e-5;
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;
    private readonly string _databaseName = $"ImpliedJoin_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);
        await new ScriptDeployer(Options).DeployAsync("""
            CREATE TABLE dbo.IjA (K INT NULL, S VARCHAR(10) NULL, D DECIMAL(9,2) NULL, Z INT NOT NULL, D0 DECIMAL(9,0) NULL, T DATETIME NULL);
            CREATE TABLE dbo.IjB (K INT NULL, S VARCHAR(10) NULL, D DECIMAL(9,2) NULL, Z INT NOT NULL, D0 DECIMAL(9,0) NULL, T DATETIME NULL);
            GO
            WITH N AS (SELECT TOP (5000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT dbo.IjA SELECT CASE WHEN n % 50 = 0 THEN NULL ELSE n % 400 END, CASE WHEN n % 50 = 0 THEN NULL ELSE CAST(n % 400 AS VARCHAR(10)) END, CASE WHEN n % 50 = 0 THEN NULL ELSE (n % 400) / 4.0 END, n % 50, CASE WHEN n % 50 = 0 THEN NULL ELSE n % 400 END, CASE WHEN n % 50 = 0 THEN NULL ELSE DATEADD(DAY, n % 400, '2020-01-01') END FROM N;
            WITH N AS (SELECT TOP (2500) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT dbo.IjB SELECT CASE WHEN n % 40 = 0 THEN NULL ELSE (n * 7) % 500 END, CASE WHEN n % 40 = 0 THEN NULL ELSE CAST((n * 7) % 500 AS VARCHAR(10)) END, CASE WHEN n % 40 = 0 THEN NULL ELSE ((n * 7) % 500) / 4.0 END, n % 30, CASE WHEN n % 40 = 0 THEN NULL ELSE (n * 7) % 500 END, CASE WHEN n % 40 = 0 THEN NULL ELSE DATEADD(DAY, (n * 7) % 500, '2020-01-01') END FROM N;
            GO
            CREATE STATISTICS S_IjAK ON dbo.IjA (K) WITH FULLSCAN;
            CREATE STATISTICS S_IjAS ON dbo.IjA (S) WITH FULLSCAN;
            CREATE STATISTICS S_IjAD ON dbo.IjA (D) WITH FULLSCAN;
            CREATE STATISTICS S_IjAZ ON dbo.IjA (Z) WITH FULLSCAN;
            CREATE STATISTICS S_IjBK ON dbo.IjB (K) WITH FULLSCAN;
            CREATE STATISTICS S_IjBS ON dbo.IjB (S) WITH FULLSCAN;
            CREATE STATISTICS S_IjBD ON dbo.IjB (D) WITH FULLSCAN;
            CREATE STATISTICS S_IjBZ ON dbo.IjB (Z) WITH FULLSCAN;
            CREATE STATISTICS S_IjAD0 ON dbo.IjA (D0) WITH FULLSCAN;
            CREATE STATISTICS S_IjBD0 ON dbo.IjB (D0) WITH FULLSCAN;
            CREATE STATISTICS S_IjAT ON dbo.IjA (T) WITH FULLSCAN;
            CREATE STATISTICS S_IjBT ON dbo.IjB (T) WITH FULLSCAN;
            GO
            """, _databaseName);
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    [Theory]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a WHERE EXISTS (SELECT 1 FROM dbo.IjB b WHERE a.K = b.K) AND a.K = 100")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a WHERE EXISTS (SELECT 1 FROM dbo.IjB b WHERE a.K = b.K AND b.K = 100)")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a WHERE NOT EXISTS (SELECT 1 FROM dbo.IjB b WHERE a.K = b.K) AND a.K = 100")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a WHERE NOT EXISTS (SELECT 1 FROM dbo.IjB b WHERE a.K = b.K) AND a.K = 101")]
    [InlineData("SELECT 1 AS c FROM dbo.IjB b WHERE NOT EXISTS (SELECT 1 FROM dbo.IjA a WHERE a.K = b.K) AND b.K = 101")]
    [InlineData("SELECT 1 AS c FROM dbo.IjB b WHERE EXISTS (SELECT 1 FROM dbo.IjA a WHERE a.K = b.K) AND b.K = 450")]
    [InlineData("SELECT 1 AS c FROM dbo.IjB b WHERE NOT EXISTS (SELECT 1 FROM dbo.IjA a WHERE a.K = b.K) AND b.K = 450")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a WHERE EXISTS (SELECT 1 FROM dbo.IjB b WHERE a.K = b.K) AND a.K = 450")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a JOIN dbo.IjB b ON a.D = b.D WHERE a.D = 25.00")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a JOIN dbo.IjB b ON a.D = b.D WHERE b.D = 25.00")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a JOIN dbo.IjB b ON a.D = b.D WHERE a.D > 25.00")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a JOIN dbo.IjB b ON a.D = b.D WHERE a.D < 25.00")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a JOIN dbo.IjB b ON a.D = b.D WHERE a.D BETWEEN 25.00 AND 50.00")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a JOIN dbo.IjB b ON a.D = b.D WHERE a.D = 25.00 AND b.D = 25.00")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a JOIN dbo.IjB b ON a.K = b.K WHERE b.K = 100")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a JOIN dbo.IjB b ON a.K = b.K WHERE b.K > 100")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a JOIN dbo.IjB b ON a.K = b.K WHERE b.K < 100")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a JOIN dbo.IjB b ON a.K = b.K WHERE b.K BETWEEN 100 AND 200")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a JOIN dbo.IjB b ON a.K = b.K WHERE b.K IN (100, 200)")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a JOIN dbo.IjB b ON a.K = b.K WHERE a.K = 100")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a JOIN dbo.IjB b ON a.K = b.K WHERE a.K = 102")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a JOIN dbo.IjB b ON a.K = b.K WHERE a.K > 100")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a JOIN dbo.IjB b ON a.K = b.K WHERE a.K BETWEEN 100 AND 200")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a JOIN dbo.IjB b ON a.K = b.K WHERE a.K IN (100, 200)")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a JOIN dbo.IjB b ON a.K = b.K WHERE (a.K > 100 AND a.K < 150) OR a.K > 300")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a JOIN dbo.IjB b ON a.K = b.K WHERE a.K > 100 AND b.K < 300")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a JOIN dbo.IjB b ON a.K = b.K WHERE a.K = 100 AND b.Z < 5")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a LEFT JOIN dbo.IjB b ON a.K = b.K WHERE b.K = 100")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a LEFT JOIN dbo.IjB b ON a.K = b.K WHERE b.K > 100")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a LEFT JOIN dbo.IjB b ON a.K = b.K WHERE a.K = 100")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a LEFT JOIN dbo.IjB b ON a.K = b.K AND b.K > 100")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a LEFT JOIN dbo.IjB b ON a.K = b.K AND a.K > 100")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a LEFT JOIN dbo.IjB b ON a.K = b.K AND a.Z < 5")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a RIGHT JOIN dbo.IjB b ON a.K = b.K WHERE b.K = 100")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a RIGHT JOIN dbo.IjB b ON a.K = b.K WHERE a.K = 100")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a WHERE EXISTS (SELECT 1 FROM dbo.IjB b WHERE a.K = b.K) AND a.K > 100")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a WHERE EXISTS (SELECT 1 FROM dbo.IjB b WHERE a.K = b.K AND b.K > 100)")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a WHERE NOT EXISTS (SELECT 1 FROM dbo.IjB b WHERE a.K = b.K) AND a.K > 100")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a JOIN dbo.IjB b ON a.K = b.K AND a.Z = b.Z WHERE a.K = 100")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a JOIN dbo.IjB b ON a.K = b.K AND a.Z = b.Z WHERE a.Z = 7")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a JOIN dbo.IjB b ON a.K = b.K AND a.Z = b.Z WHERE a.K > 100")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a JOIN dbo.IjB b ON a.K = b.K AND a.Z = b.Z WHERE a.Z < 7")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a JOIN dbo.IjB b ON a.K = b.K AND a.Z = b.Z WHERE a.K BETWEEN 100 AND 105")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a JOIN dbo.IjB b ON a.K = b.K AND a.Z = b.Z WHERE a.K > 100 AND a.Z < 7")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a JOIN dbo.IjB b ON a.D0 = b.D0 WHERE a.D0 = 100")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a JOIN dbo.IjB b ON a.D0 = b.D0 WHERE a.D0 > 100")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a JOIN dbo.IjB b ON a.D0 = b.D0 WHERE b.D0 BETWEEN 100 AND 200")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a JOIN dbo.IjB b ON a.T = b.T WHERE a.T = '2020-04-10'")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a JOIN dbo.IjB b ON a.T = b.T WHERE a.T > '2020-04-10'")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a WHERE NOT EXISTS (SELECT 1 FROM dbo.IjB b)")]
    [InlineData("SELECT 1 AS c FROM dbo.IjB b WHERE NOT EXISTS (SELECT 1 FROM dbo.IjA a WHERE a.Z = 7)")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a WHERE EXISTS (SELECT 1 FROM dbo.IjB b)")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a JOIN dbo.IjB b ON a.K = b.K WHERE a.K = 101 OPTION (QUERYTRACEON 2324)")]
    [InlineData("SELECT 1 AS c FROM dbo.IjB b WHERE NOT EXISTS (SELECT 1 FROM dbo.IjA a WHERE a.K = b.K) AND b.K = 101 OPTION (HASH JOIN)")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a JOIN dbo.IjB b ON a.K = b.K WHERE a.K IS NULL")]
    public async Task ImpliedPredicateOnTheOtherSideMatchesServer(string sql)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var hinted = sql.EndsWith(')') && sql.Contains(" OPTION (", StringComparison.Ordinal)
            ? $"{sql[..^1]}, RECOMPILE, USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_170'));"
            : $"{sql} OPTION (RECOMPILE, USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_170'));";
        var server = await JoinEstimateParityOracleTests.ServerRowsAsync(connStr, hinted);
        var ours = JoinEstimateParityOracleTests.OurJoinRows(sql, catalog, CardinalityModelOptions.New(170));
        Assert.True(
            ours >= (server * (1.0 - ShowplanRelativePrecision)) - 1e-6 && ours <= (server * (1.0 + ShowplanRelativePrecision)) + 1e-6,
            $"{sql} server={server} ours={ours}");
    }

    [Theory]
    [InlineData("SELECT 1 AS c FROM dbo.IjB b WHERE NOT EXISTS (SELECT 1 FROM dbo.IjA a WHERE a.K = b.K) AND b.K = 101")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a WHERE NOT EXISTS (SELECT 1 FROM dbo.IjB b)")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a WHERE EXISTS (SELECT 1 FROM dbo.IjB b)")]
    [InlineData("SELECT 1 AS c FROM dbo.IjB b WHERE EXISTS (SELECT 1 FROM dbo.IjA a WHERE a.K = b.K) AND b.K = 101")]
    public async Task LegacyFilteringJoinWithoutAConditionMatchesServer(string sql)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var server = await JoinEstimateParityOracleTests.ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE, USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION'));");
        var ours = JoinEstimateParityOracleTests.OurJoinRows(sql, catalog, CardinalityModelOptions.Legacy(170));
        Assert.True(
            ours >= (server * (1.0 - ShowplanRelativePrecision)) - 1e-6 && ours <= (server * (1.0 + ShowplanRelativePrecision)) + 1e-6,
            $"{sql} server={server} ours={ours}");
    }

    [Theory]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a LEFT JOIN dbo.IjB b ON a.K = b.K AND a.K = 100")]
    [InlineData("SELECT 1 AS c FROM dbo.IjA a RIGHT JOIN dbo.IjB b ON a.K = b.K AND b.K = 100")]
    public async Task ImpliedPredicateShapesBeyondTheModelAreDeclined(string sql)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var server = await JoinEstimateParityOracleTests.ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE, USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_170'));");
        Assert.True(server > 0.0);
        var declined = Assert.Throws<InvalidOperationException>(() => JoinEstimateParityOracleTests.OurJoinRows(sql, catalog, CardinalityModelOptions.New(170)));
        Assert.False(string.IsNullOrEmpty(declined.Message));
    }
}
