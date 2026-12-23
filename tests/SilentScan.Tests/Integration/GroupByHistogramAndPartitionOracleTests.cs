using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class GroupByHistogramAndPartitionOracleTests : IAsyncLifetime
{
    private const double ShowplanRelativePrecision = 1e-4;
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;
    private readonly string _databaseName = $"GbHistPart_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.GbT (Id INT NOT NULL PRIMARY KEY, A INT NOT NULL, B INT NOT NULL, C INT NOT NULL);
            CREATE TABLE dbo.GbU (Id INT NOT NULL PRIMARY KEY, A INT NOT NULL);
            CREATE TABLE dbo.GbSkew (Id INT NOT NULL PRIMARY KEY, A INT NOT NULL, B INT NOT NULL);
            GO
            INSERT INTO dbo.GbT (Id, A, B, C)
            SELECT n, n % 50, n % 50, n % 11
            FROM (SELECT TOP (5000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) t;
            INSERT INTO dbo.GbU (Id, A)
            SELECT n, n % 25
            FROM (SELECT TOP (200) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS n FROM sys.all_objects) t;
            GO
            INSERT INTO dbo.GbSkew (Id, A, B) SELECT n, CASE WHEN n % 2 = 0 THEN 1 WHEN n % 5 = 0 THEN 2 ELSE n % 23 END, n % 7 FROM (SELECT TOP (4000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) t;
            CREATE STATISTICS S_GbSkew_A ON dbo.GbSkew (A) WITH FULLSCAN;
            CREATE STATISTICS S_GbSkew_B ON dbo.GbSkew (B) WITH FULLSCAN;
            CREATE STATISTICS S_GbT_A ON dbo.GbT (A) WITH FULLSCAN;
            CREATE STATISTICS S_GbT_B ON dbo.GbT (B) WITH FULLSCAN;
            CREATE STATISTICS S_GbT_C ON dbo.GbT (C) WITH FULLSCAN;
            CREATE STATISTICS S_GbT_AB ON dbo.GbT (A, B) WITH FULLSCAN;
            CREATE STATISTICS S_GbU_A ON dbo.GbU (A) WITH FULLSCAN;
            """,
            _databaseName);
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    [Theory]
    [InlineData("SELECT A, B, C, COUNT(*) AS Cnt FROM dbo.GbT GROUP BY A, B, C")]
    [InlineData("SELECT g.A, g.B FROM (SELECT A, B, COUNT(*) AS Cnt FROM dbo.GbT WHERE A < 10 GROUP BY A, B) g WHERE g.A = 2")]
    [InlineData("SELECT u.Id FROM dbo.GbU u JOIN (SELECT A, B FROM dbo.GbT WHERE A < 10 GROUP BY A, B) g ON g.A = u.A")]
    [InlineData("SELECT A, B FROM dbo.GbT WHERE A < 10 GROUP BY A, B")]
    [InlineData("SELECT A FROM dbo.GbT WHERE A < 10 GROUP BY A")]
    [InlineData("SELECT u.Id FROM dbo.GbU u JOIN (SELECT A, B FROM dbo.GbT GROUP BY A, B) g ON g.A = u.A")]
    [InlineData("SELECT u.Id FROM dbo.GbU u JOIN (SELECT A FROM dbo.GbT WHERE A < 10 GROUP BY A) g ON g.A = u.A")]
    [InlineData("SELECT u.Id FROM dbo.GbU u JOIN dbo.GbT g ON g.A = u.A WHERE g.A < 10")]
    [InlineData("SELECT u.Id FROM dbo.GbU u WHERE u.A < 10")]
    [InlineData("SELECT u.Id FROM dbo.GbU u JOIN (SELECT A, B FROM dbo.GbT WHERE A < 10 GROUP BY A, B) g ON g.B = u.A")]
    [InlineData("SELECT u.Id FROM dbo.GbU u JOIN (SELECT A, B FROM dbo.GbT WHERE A < 10 GROUP BY A, B) g ON g.A = u.A WHERE u.A < 10")]
    [InlineData("SELECT u.Id FROM dbo.GbU u JOIN (SELECT A, B FROM dbo.GbSkew GROUP BY A, B) g ON g.A = u.A")]
    [InlineData("SELECT u.Id FROM dbo.GbU u JOIN (SELECT A, B FROM dbo.GbSkew WHERE A < 15 GROUP BY A, B) g ON g.A = u.A")]
    [InlineData("SELECT u.Id FROM dbo.GbU u JOIN (SELECT A FROM dbo.GbSkew GROUP BY A) g ON g.A = u.A")]
    public async Task GroupByMultiColAndHistogramReplacement_MatchesServer(string sql)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var server = await JoinEstimateParityOracleTests.ServerRowsAsync(
            connStr,
            $"{sql} OPTION (RECOMPILE, USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_170'));");
        var ours = JoinEstimateParityOracleTests.OurJoinRows(sql, catalog, CardinalityModelOptions.New(170));
        var tolerance = Math.Max(1e-4, server * ShowplanRelativePrecision);
        Assert.True(
            Math.Abs(ours - server) <= tolerance,
            $"{sql} => SilentScan={ours:G10}, SQLServer={server:G10}");
    }
}
