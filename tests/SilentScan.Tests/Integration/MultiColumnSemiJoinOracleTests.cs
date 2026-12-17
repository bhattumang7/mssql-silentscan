using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

public sealed class MultiColumnSemiJoinOracleTests : IAsyncLifetime
{
    private const double ShowplanRelativePrecision = 2e-5;
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;
    private readonly string _databaseName = $"McSemi_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);
        await new ScriptDeployer(Options).DeployAsync("""
            CREATE TABLE dbo.McA (X INT NOT NULL, Y INT NOT NULL, Z INT NOT NULL);
            CREATE TABLE dbo.McB (X INT NOT NULL, Y INT NOT NULL, Z INT NOT NULL);
            GO
            INSERT dbo.McA SELECT n % 100, (n * 7) % 40, n % 9 FROM (SELECT TOP (4000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) t;
            INSERT dbo.McB SELECT 20 + n % 50, (n * 3) % 30, n % 4 FROM (SELECT TOP (1500) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) t;
            GO
            CREATE STATISTICS S_McA_X ON dbo.McA (X) WITH FULLSCAN;
            CREATE STATISTICS S_McA_Y ON dbo.McA (Y) WITH FULLSCAN;
            CREATE STATISTICS S_McA_Z ON dbo.McA (Z) WITH FULLSCAN;
            CREATE STATISTICS S_McA_XY ON dbo.McA (X, Y) WITH FULLSCAN;
            CREATE STATISTICS S_McB_X ON dbo.McB (X) WITH FULLSCAN;
            CREATE STATISTICS S_McB_Y ON dbo.McB (Y) WITH FULLSCAN;
            CREATE STATISTICS S_McB_Z ON dbo.McB (Z) WITH FULLSCAN;
            CREATE STATISTICS S_McB_XY ON dbo.McB (X, Y) WITH FULLSCAN;
            """, _databaseName);
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    [Theory]
    [InlineData("SELECT 1 AS c FROM dbo.McA a WHERE EXISTS (SELECT 1 FROM dbo.McB b WHERE a.X = b.X)")]
    [InlineData("SELECT 1 AS c FROM dbo.McA a WHERE EXISTS (SELECT 1 FROM dbo.McB b WHERE a.Y = b.Y)")]
    [InlineData("SELECT 1 AS c FROM dbo.McA a WHERE EXISTS (SELECT 1 FROM dbo.McB b WHERE a.X = b.X AND a.Y = b.Y)")]
    [InlineData("SELECT 1 AS c FROM dbo.McA a WHERE EXISTS (SELECT 1 FROM dbo.McB b WHERE a.X = b.X AND a.Z = b.Z)")]
    [InlineData("SELECT 1 AS c FROM dbo.McB b WHERE EXISTS (SELECT 1 FROM dbo.McA a WHERE a.X = b.X AND a.Y = b.Y)")]
    [InlineData("SELECT 1 AS c FROM dbo.McB b WHERE EXISTS (SELECT 1 FROM dbo.McA a WHERE a.X = b.X AND a.Z = b.Z)")]
    [InlineData("SELECT 1 AS c FROM dbo.McA a WHERE NOT EXISTS (SELECT 1 FROM dbo.McB b WHERE a.X = b.X)")]
    [InlineData("SELECT 1 AS c FROM dbo.McA a WHERE NOT EXISTS (SELECT 1 FROM dbo.McB b WHERE a.Y = b.Y)")]
    [InlineData("SELECT 1 AS c FROM dbo.McA a WHERE NOT EXISTS (SELECT 1 FROM dbo.McB b WHERE a.X = b.X AND a.Y = b.Y)")]
    [InlineData("SELECT 1 AS c FROM dbo.McA a WHERE NOT EXISTS (SELECT 1 FROM dbo.McB b WHERE a.X = b.X AND a.Z = b.Z)")]
    [InlineData("SELECT 1 AS c FROM dbo.McA a WHERE EXISTS (SELECT 1 FROM dbo.McB b WHERE a.Y = b.Y AND a.Z = b.Z)")]
    [InlineData("SELECT 1 AS c FROM dbo.McA a WHERE NOT EXISTS (SELECT 1 FROM dbo.McB b WHERE a.Y = b.Y AND a.Z = b.Z)")]
    [InlineData("SELECT 1 AS c FROM dbo.McB b WHERE EXISTS (SELECT 1 FROM dbo.McA a WHERE a.Y = b.Y AND a.Z = b.Z)")]
    public async Task MultiColumnSemiAndAntiJoinMatchesServer(string sql)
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

    [Theory]
    [InlineData("SELECT 1 AS c FROM dbo.McA a WHERE EXISTS (SELECT 1 FROM dbo.McB b WHERE a.X = b.X AND a.Y = b.Y AND a.Z = b.Z)")]
    [InlineData("SELECT 1 AS c FROM dbo.McA a WHERE NOT EXISTS (SELECT 1 FROM dbo.McB b WHERE a.X = b.X AND a.Y = b.Y AND a.Z = b.Z)")]
    [InlineData("SELECT 1 AS c FROM dbo.McB b WHERE EXISTS (SELECT 1 FROM dbo.McA a WHERE a.X = b.X AND a.Y = b.Y AND a.Z = b.Z)")]
    [InlineData("SELECT 1 AS c FROM dbo.McB b WHERE NOT EXISTS (SELECT 1 FROM dbo.McA a WHERE a.X = b.X AND a.Y = b.Y AND a.Z = b.Z)")]
    [InlineData("SELECT 1 AS c FROM dbo.McB b WHERE NOT EXISTS (SELECT 1 FROM dbo.McA a WHERE a.X = b.X AND a.Y = b.Y)")]
    [InlineData("SELECT 1 AS c FROM dbo.McB b WHERE NOT EXISTS (SELECT 1 FROM dbo.McA a WHERE a.X = b.X AND a.Z = b.Z)")]
    [InlineData("SELECT 1 AS c FROM dbo.McB b WHERE NOT EXISTS (SELECT 1 FROM dbo.McA a WHERE a.Y = b.Y AND a.Z = b.Z)")]
    public async Task MultiColumnSemiAndAntiJoinShapesBeyondTheModelAreDeclined(string sql)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var server = await JoinEstimateParityOracleTests.ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE, USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_170'));");
        Assert.True(server > 0.0);
        var declined = Assert.Throws<InvalidOperationException>(() => JoinEstimateParityOracleTests.OurJoinRows(sql, catalog, CardinalityModelOptions.New(170)));
        Assert.False(string.IsNullOrEmpty(declined.Message));
    }
}
