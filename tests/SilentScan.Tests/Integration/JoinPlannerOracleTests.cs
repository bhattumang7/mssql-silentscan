using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

public sealed class JoinPlannerDatabase : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    public string Name { get; } = $"JoinPlanner_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(Name);
        await new ScriptDeployer(Options).DeployAsync("""
            CREATE TABLE dbo.PlA (X INT NOT NULL, Y INT NOT NULL, Z INT NOT NULL, N INT NULL);
            CREATE TABLE dbo.PlB (X INT NOT NULL, Y INT NOT NULL, Z INT NOT NULL, N INT NULL);
            GO
            INSERT dbo.PlA SELECT n % 100, (n * 7) % 40, n % 9, CASE WHEN n % 10 = 0 THEN NULL ELSE n % 60 END FROM (SELECT TOP (4000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) t;
            INSERT dbo.PlB SELECT 20 + n % 50, (n * 3) % 30, n % 4, CASE WHEN n % 5 = 0 THEN NULL ELSE n % 25 END FROM (SELECT TOP (1500) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) t;
            GO
            CREATE STATISTICS S_PlA_X ON dbo.PlA (X) WITH FULLSCAN;
            CREATE STATISTICS S_PlA_Y ON dbo.PlA (Y) WITH FULLSCAN;
            CREATE STATISTICS S_PlA_Z ON dbo.PlA (Z) WITH FULLSCAN;
            CREATE STATISTICS S_PlA_N ON dbo.PlA (N) WITH FULLSCAN;
            CREATE STATISTICS S_PlA_XY ON dbo.PlA (X, Y) WITH FULLSCAN;
            CREATE STATISTICS S_PlB_X ON dbo.PlB (X) WITH FULLSCAN;
            CREATE STATISTICS S_PlB_Y ON dbo.PlB (Y) WITH FULLSCAN;
            CREATE STATISTICS S_PlB_Z ON dbo.PlB (Z) WITH FULLSCAN;
            CREATE STATISTICS S_PlB_N ON dbo.PlB (N) WITH FULLSCAN;
            CREATE STATISTICS S_PlB_XY ON dbo.PlB (X, Y) WITH FULLSCAN;
            """, Name);
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(Name);
}

[Trait("Category", "Oracle")]
public sealed class JoinPlannerOracleTests(JoinPlannerDatabase database) : IClassFixture<JoinPlannerDatabase>
{
    private const double ShowplanRelativePrecision = 2e-5;
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    [Theory]
    [InlineData("SELECT 1 AS c FROM dbo.PlA a JOIN dbo.PlB b ON a.X = b.X AND a.Y = b.Y")]
    [InlineData("SELECT 1 AS c FROM dbo.PlA a JOIN dbo.PlB b ON a.Y = b.Y AND a.Z = b.Z")]
    [InlineData("SELECT 1 AS c FROM dbo.PlA a JOIN dbo.PlB b ON a.X = b.X AND a.Y = b.Y AND a.Z = b.Z")]
    [InlineData("SELECT 1 AS c FROM dbo.PlA a LEFT JOIN dbo.PlB b ON a.X = b.X AND a.Y = b.Y")]
    [InlineData("SELECT 1 AS c FROM dbo.PlA a JOIN dbo.PlB b ON a.X = b.X AND a.Y < b.Y")]
    [InlineData("SELECT 1 AS c FROM dbo.PlA a WHERE EXISTS (SELECT 1 FROM dbo.PlB b WHERE a.X = b.X AND a.Y < b.Y)")]
    [InlineData("SELECT 1 AS c FROM dbo.PlA a WHERE NOT EXISTS (SELECT 1 FROM dbo.PlB b WHERE a.X = b.X AND a.Y < b.Y)")]
    [InlineData("SELECT 1 AS c FROM dbo.PlA a WHERE EXISTS (SELECT 1 FROM dbo.PlB b WHERE a.Y < b.Y AND a.X = b.X)")]
    [InlineData("SELECT 1 AS c FROM dbo.PlA a WHERE EXISTS (SELECT 1 FROM dbo.PlB b WHERE a.X = b.X AND b.Z = 1)")]
    [InlineData("SELECT 1 AS c FROM dbo.PlA a WHERE NOT EXISTS (SELECT 1 FROM dbo.PlB b WHERE a.X = b.X AND b.Z = 1)")]
    [InlineData("SELECT 1 AS c FROM dbo.PlA a JOIN dbo.PlB b ON a.N = b.N OR a.N IS NULL")]
    [InlineData("SELECT 1 AS c FROM dbo.PlA a JOIN dbo.PlB b ON a.N = b.N OR a.N IS NULL OR b.N IS NULL")]
    [InlineData("SELECT 1 AS c FROM dbo.PlA a WHERE EXISTS (SELECT 1 FROM dbo.PlB b WHERE a.N = b.N OR a.N IS NULL)")]
    [InlineData("SELECT 1 AS c FROM dbo.PlA a WHERE EXISTS (SELECT 1 FROM dbo.PlB b WHERE a.N = b.N OR b.N IS NULL)")]
    [InlineData("SELECT 1 AS c FROM dbo.PlA a WHERE NOT EXISTS (SELECT 1 FROM dbo.PlB b WHERE a.N = b.N OR b.N IS NULL)")]
    public async Task PlannedJoinEstimateMatchesServer(string sql)
    {
        var connStr = Options.BuildConnectionString(database.Name);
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
