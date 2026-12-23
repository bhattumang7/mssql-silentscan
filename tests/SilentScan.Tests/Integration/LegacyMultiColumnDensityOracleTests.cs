using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class LegacyMultiColumnDensityOracleTests : IAsyncLifetime
{
    private const double ShowplanRelativePrecision = 2e-5;
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;
    private readonly string _databaseName = $"LegacyDensity_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);
        await new ScriptDeployer(Options).DeployAsync("""
            CREATE TABLE dbo.DnA (x INT NOT NULL, y INT NOT NULL, z INT NOT NULL);
            CREATE TABLE dbo.DnB (x INT NOT NULL, y INT NOT NULL, z INT NOT NULL);
            CREATE TABLE dbo.DnC (x INT NOT NULL, y INT NOT NULL, z INT NOT NULL);
            CREATE TABLE dbo.DnE (x INT NOT NULL, y INT NOT NULL, z INT NOT NULL);
            GO
            WITH N AS (SELECT TOP (2000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT dbo.DnE SELECT n % 50 + 75, (n % 50) % 10, n % 5 FROM N;
            WITH N AS (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT dbo.DnA SELECT n % 100, (n % 100) % 10, n % 7 FROM N;
            WITH N AS (SELECT TOP (2000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT dbo.DnB SELECT n % 50, (n % 50) % 10, n % 5 FROM N;
            WITH N AS (SELECT TOP (2000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT dbo.DnC SELECT n % 50, (n % 50) % 10, n % 5 FROM N;
            GO
            CREATE STATISTICS S_DnAX ON dbo.DnA (x) WITH FULLSCAN;
            CREATE STATISTICS S_DnAY ON dbo.DnA (y) WITH FULLSCAN;
            CREATE STATISTICS S_DnAZ ON dbo.DnA (z) WITH FULLSCAN;
            CREATE STATISTICS S_DnAXY ON dbo.DnA (x, y) WITH FULLSCAN;
            CREATE STATISTICS S_DnBX ON dbo.DnB (x) WITH FULLSCAN;
            CREATE STATISTICS S_DnBY ON dbo.DnB (y) WITH FULLSCAN;
            CREATE STATISTICS S_DnBZ ON dbo.DnB (z) WITH FULLSCAN;
            CREATE STATISTICS S_DnBXY ON dbo.DnB (y, x) WITH FULLSCAN;
            CREATE STATISTICS S_DnCX ON dbo.DnC (x) WITH FULLSCAN;
            CREATE STATISTICS S_DnCY ON dbo.DnC (y) WITH FULLSCAN;
            CREATE STATISTICS S_DnCZ ON dbo.DnC (z) WITH FULLSCAN;
            CREATE STATISTICS S_DnEX ON dbo.DnE (x) WITH FULLSCAN;
            CREATE STATISTICS S_DnEY ON dbo.DnE (y) WITH FULLSCAN;
            GO
            CREATE TABLE dbo.LpA (k INT NOT NULL, y INT NOT NULL, z INT NOT NULL);
            CREATE TABLE dbo.LpB (k INT NOT NULL);
            CREATE TABLE dbo.LpC (k INT NOT NULL);
            GO
            WITH N AS (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT dbo.LpA SELECT n % 100, n % 1000, n % 7 FROM N;
            WITH N AS (SELECT TOP (2000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT dbo.LpB SELECT n % 5 FROM N;
            WITH N AS (SELECT TOP (1900) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT dbo.LpC SELECT n % 95 FROM N;
            GO
            CREATE STATISTICS S_LpAK ON dbo.LpA (k) WITH FULLSCAN;
            CREATE STATISTICS S_LpAY ON dbo.LpA (y) WITH FULLSCAN;
            CREATE STATISTICS S_LpAZ ON dbo.LpA (z) WITH FULLSCAN;
            CREATE STATISTICS S_LpBK ON dbo.LpB (k) WITH FULLSCAN;
            CREATE STATISTICS S_LpCK ON dbo.LpC (k) WITH FULLSCAN;
            GO
            """, _databaseName);
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    [Theory]
    [InlineData("SELECT 1 AS c FROM dbo.DnA a JOIN dbo.DnB b ON a.x = b.x AND a.y = b.y")]
    [InlineData("SELECT 1 AS c FROM dbo.DnA a JOIN dbo.DnB b ON a.y = b.y AND a.x = b.x")]
    [InlineData("SELECT 1 AS c FROM dbo.DnA a JOIN dbo.DnC b ON a.x = b.x AND a.y = b.y")]
    [InlineData("SELECT 1 AS c FROM dbo.DnC a JOIN dbo.DnB b ON a.x = b.x AND a.y = b.y")]
    [InlineData("SELECT 1 AS c FROM dbo.DnA a JOIN dbo.DnB b ON a.x = b.x AND a.z = b.z")]
    [InlineData("SELECT 1 AS c FROM dbo.DnA a JOIN dbo.DnB b ON a.x = b.x AND a.y = b.y WHERE a.z = 3")]
    [InlineData("SELECT 1 AS c FROM dbo.DnA a JOIN dbo.DnB b ON a.x = b.x AND a.y = b.y WHERE a.x = 7")]
    [InlineData("SELECT 1 AS c FROM dbo.DnA a JOIN dbo.DnB b ON a.x = b.x AND a.y = b.y WHERE a.y = 7")]
    [InlineData("SELECT 1 AS c FROM dbo.DnA a JOIN dbo.DnB b ON a.x = b.x AND a.y = b.y WHERE a.x < 20")]
    [InlineData("SELECT 1 AS c FROM dbo.DnA a JOIN dbo.DnB b ON a.x = b.x AND a.y = b.y AND a.z < b.z")]
    [InlineData("SELECT 1 AS c FROM dbo.DnA a LEFT JOIN dbo.DnB b ON a.x = b.x AND a.y = b.y")]
    [InlineData("SELECT 1 AS c FROM dbo.DnA a WHERE EXISTS (SELECT 1 FROM dbo.DnB b WHERE a.x = b.x AND a.y = b.y)")]
    [InlineData("SELECT 1 AS c FROM dbo.DnA a WHERE NOT EXISTS (SELECT 1 FROM dbo.DnB b WHERE a.x = b.x AND a.y = b.y)")]
    [InlineData("SELECT x FROM dbo.DnA WHERE x = 7 AND y = 7")]
    [InlineData("SELECT x FROM dbo.DnA WHERE y = 7 AND x = 7")]
    [InlineData("SELECT x FROM dbo.DnA WHERE x = 7 AND y = 7 AND z < 3")]
    [InlineData("SELECT x FROM dbo.DnA WHERE x = 7 AND z = 3")]
    [InlineData("SELECT x FROM dbo.DnA WHERE x = 7 AND y = 3")]
    [InlineData("SELECT 1 AS c FROM dbo.DnA a JOIN dbo.DnB b ON a.x = b.x AND a.y = b.y WHERE a.x = 7 AND a.z = 3")]
    [InlineData("SELECT 1 AS c FROM dbo.DnA a JOIN dbo.DnB b ON a.x = b.x AND a.y = b.y WHERE a.x < 20 AND a.z = 3")]
    [InlineData("SELECT 1 AS c FROM dbo.DnA a JOIN dbo.DnB b ON a.x = b.x AND a.y = b.y WHERE a.x < 20 AND a.y < 5")]
    [InlineData("SELECT x, y FROM dbo.DnA GROUP BY x, y")]
    [InlineData("SELECT DISTINCT y, x FROM dbo.DnA")]
    [InlineData("SELECT x, z FROM dbo.DnA GROUP BY x, z")]
    [InlineData("SELECT x, y, z FROM dbo.DnA GROUP BY x, y, z")]
    [InlineData("SELECT y, x FROM dbo.DnB GROUP BY y, x")]
    [InlineData("SELECT y, x FROM dbo.DnA WHERE z = 3 GROUP BY y, x")]
    [InlineData("SELECT x, y FROM dbo.DnA WHERE x = 7 GROUP BY x, y")]
    [InlineData("SELECT x, y FROM dbo.DnA WHERE x < 20 GROUP BY x, y")]
    [InlineData("SELECT x, z FROM dbo.DnC WHERE z = 3 GROUP BY x, z")]
    [InlineData("SELECT x, z FROM dbo.DnC WHERE x < 5 GROUP BY x, z")]
    [InlineData("SELECT 1 AS c FROM (SELECT a.x, a.y FROM dbo.DnA a JOIN dbo.DnB b ON a.x = b.x) j JOIN dbo.DnB c ON c.x = j.x AND c.y = j.y")]
    [InlineData("SELECT 1 AS c FROM (SELECT a.x, a.y FROM dbo.DnA a JOIN dbo.DnB b ON a.x = b.x) j JOIN dbo.DnC c ON c.x = j.x AND c.y = j.y")]
    [InlineData("SELECT 1 AS c FROM dbo.DnA a JOIN dbo.DnB b ON a.x = b.x AND a.y = b.y AND a.z <> b.z")]
    [InlineData("SELECT 1 AS c FROM dbo.DnA a WHERE EXISTS (SELECT 1 FROM dbo.DnB b WHERE a.x = b.x AND a.z = b.z)")]
    [InlineData("SELECT a.x, a.y FROM dbo.DnA a JOIN dbo.DnB b ON a.x = b.x GROUP BY a.x, a.y")]
    [InlineData("SELECT a.x, b.x AS w FROM dbo.DnA a JOIN dbo.DnB b ON a.x = b.x GROUP BY a.x, b.x")]
    [InlineData("SELECT DISTINCT a.z, b.z AS w FROM dbo.DnA a JOIN dbo.DnB b ON a.x = b.x")]
    [InlineData("SELECT a.y, a.z FROM dbo.DnA a JOIN dbo.DnC b ON a.x = b.x AND a.y = b.y GROUP BY a.y, a.z")]
    [InlineData("SELECT x, y FROM dbo.DnA UNION SELECT x, y FROM dbo.DnB")]
    [InlineData("SELECT x FROM dbo.DnA UNION SELECT x FROM dbo.DnB")]
    [InlineData("SELECT x, y FROM dbo.DnA UNION SELECT x, y FROM dbo.DnB UNION SELECT x, y FROM dbo.DnC")]
    [InlineData("SELECT x, y FROM (SELECT x, y FROM dbo.DnA UNION ALL SELECT x, y FROM dbo.DnB) u GROUP BY x, y")]
    [InlineData("SELECT a.x, a.y FROM dbo.DnA a WHERE EXISTS (SELECT 1 FROM dbo.DnB b WHERE a.x = b.x) GROUP BY a.x, a.y")]
    [InlineData("SELECT a.x, a.y FROM dbo.DnA a WHERE NOT EXISTS (SELECT 1 FROM dbo.DnB b WHERE a.x = b.x) GROUP BY a.x, a.y")]
    [InlineData("SELECT b.x, b.y FROM dbo.DnA a LEFT JOIN dbo.DnB b ON a.x = b.x GROUP BY b.x, b.y")]
    [InlineData("SELECT a.x, a.y FROM dbo.DnB b RIGHT JOIN dbo.DnA a ON a.x = b.x GROUP BY a.x, a.y")]
    [InlineData("SELECT b.y, b.z FROM dbo.DnA a FULL JOIN dbo.DnB b ON a.x = b.x GROUP BY b.y, b.z")]
    [InlineData("SELECT b.x, b.y FROM dbo.DnA a LEFT JOIN dbo.DnC b ON a.x = b.x GROUP BY b.x, b.y")]
    [InlineData("SELECT b.x, b.y FROM dbo.DnA a LEFT JOIN dbo.DnC b ON a.x = b.x WHERE b.x IS NULL GROUP BY b.x, b.y")]
    [InlineData("SELECT a.y FROM dbo.DnA a JOIN dbo.DnB b ON a.x = b.x GROUP BY a.y")]
    [InlineData("SELECT b.z FROM dbo.DnA a FULL JOIN dbo.DnB b ON a.x = b.x GROUP BY b.z")]
    [InlineData("SELECT a.y FROM dbo.DnA a LEFT JOIN dbo.DnB b ON a.x = b.x WHERE b.x IS NULL")]
    [InlineData("SELECT a.y FROM dbo.DnA a LEFT JOIN dbo.DnB b ON a.x = b.x WHERE b.y IS NULL")]
    [InlineData("SELECT a.y FROM dbo.DnB b RIGHT JOIN dbo.DnA a ON a.x = b.x WHERE b.y IS NULL")]
    [InlineData("SELECT a.y FROM dbo.DnA a FULL JOIN dbo.DnB b ON a.x = b.x WHERE b.y IS NULL")]
    [InlineData("SELECT a.y FROM dbo.DnA a LEFT JOIN dbo.DnB b ON a.x = b.x WHERE b.y IS NULL OR a.z = 3")]
    [InlineData("SELECT a.z, b.z AS w FROM dbo.DnA a FULL JOIN dbo.DnE b ON a.x = b.x")]
    [InlineData("SELECT a.z FROM dbo.DnA a FULL JOIN dbo.DnE b ON a.x = b.x WHERE b.y IS NULL")]
    [InlineData("SELECT b.z FROM dbo.DnA a FULL JOIN dbo.DnE b ON a.x = b.x WHERE a.y IS NULL")]
    [InlineData("SELECT 1 AS c FROM (SELECT a.y FROM dbo.LpA a JOIN dbo.LpC b ON a.k = b.k) j JOIN dbo.DnA d ON d.x = j.y")]
    [InlineData("SELECT DISTINCT a.x, a.y FROM dbo.DnA a JOIN dbo.DnC b ON a.x = b.x AND a.y = b.y")]
    [InlineData("SELECT a.z FROM dbo.DnA a JOIN dbo.DnB b ON a.x = b.x AND a.z = b.z GROUP BY a.z")]
    [InlineData("SELECT 1 AS c FROM dbo.DnA a LEFT JOIN dbo.DnB b ON a.x = b.x AND a.x = 7 AND a.y = 7")]
    [InlineData("SELECT 1 AS c FROM dbo.DnA a FULL JOIN dbo.DnB b ON a.x = b.x AND a.x = 7 AND a.y = 7")]
    [InlineData("SELECT a.y FROM dbo.LpA a WHERE EXISTS (SELECT 1 FROM dbo.LpB b WHERE a.k = b.k) GROUP BY a.y")]
    [InlineData("SELECT a.y FROM dbo.LpA a WHERE NOT EXISTS (SELECT 1 FROM dbo.LpC b WHERE a.k = b.k) GROUP BY a.y")]
    [InlineData("SELECT a.y FROM dbo.LpA a JOIN dbo.LpB b ON a.k = b.k GROUP BY a.y")]
    [InlineData("SELECT a.y FROM dbo.LpA a JOIN dbo.LpC b ON a.k = b.k WHERE a.z = 1 GROUP BY a.y")]
    [InlineData("SELECT a.y FROM dbo.LpA a WHERE a.z = 1 AND NOT EXISTS (SELECT 1 FROM dbo.LpC b WHERE a.k = b.k) GROUP BY a.y")]
    public async Task LegacyEstimateMatchesServer(string sql)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var server = await JoinEstimateParityOracleTests.ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE, USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION'));");
        var ours = JoinEstimateParityOracleTests.OurJoinRows(sql, catalog, CardinalityModelOptions.Legacy(170));
        Assert.True(
            ours >= (server * (1.0 - ShowplanRelativePrecision)) - 1e-6 && ours <= (server * (1.0 + ShowplanRelativePrecision)) + 1e-6,
            $"{sql} server={server} ours={ours}");
    }
}
