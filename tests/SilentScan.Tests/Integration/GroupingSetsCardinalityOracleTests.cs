using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class GroupingSetsCardinalityOracleTests : IAsyncLifetime
{
    private const double ShowplanRelativePrecision = 2e-5;
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;
    private readonly string _databaseName = $"GroupingSets_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);
        await new ScriptDeployer(Options).DeployAsync("""
            CREATE TABLE dbo.GsT (A INT NOT NULL, B INT NOT NULL, C INT NOT NULL, D INT NOT NULL, E INT NOT NULL);
            GO
            INSERT dbo.GsT (A, B, C, D, E)
            SELECT ABS(CHECKSUM(NEWID())) % 10, ABS(CHECKSUM(NEWID())) % 1000, ABS(CHECKSUM(NEWID())) % 7, ABS(CHECKSUM(NEWID())) % 5, ABS(CHECKSUM(NEWID())) % 3
            FROM (SELECT TOP (20000) 1 AS x FROM sys.all_objects a CROSS JOIN sys.all_objects b) n;
            GO
            CREATE STATISTICS S_Gs_A ON dbo.GsT (A) WITH FULLSCAN;
            CREATE STATISTICS S_Gs_B ON dbo.GsT (B) WITH FULLSCAN;
            CREATE STATISTICS S_Gs_C ON dbo.GsT (C) WITH FULLSCAN;
            CREATE STATISTICS S_Gs_D ON dbo.GsT (D) WITH FULLSCAN;
            CREATE STATISTICS S_Gs_E ON dbo.GsT (E) WITH FULLSCAN;
            CREATE STATISTICS S_Gs_AB ON dbo.GsT (A, B) WITH FULLSCAN;
            """, _databaseName);
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    [Theory]
    [InlineData("SELECT A, B, COUNT(*) AS n FROM dbo.GsT GROUP BY GROUPING SETS ((A), (B))")]
    [InlineData("SELECT A, B, COUNT(*) AS n FROM dbo.GsT GROUP BY GROUPING SETS ((A, B), (A))")]
    [InlineData("SELECT A, B, COUNT(*) AS n FROM dbo.GsT GROUP BY GROUPING SETS ((A), (B), ())")]
    [InlineData("SELECT A, B, COUNT(*) AS n FROM dbo.GsT GROUP BY CUBE (A, B)")]
    [InlineData("SELECT A, B, COUNT(*) AS n FROM dbo.GsT GROUP BY ROLLUP (A, B)")]
    [InlineData("SELECT B, A, COUNT(*) AS n FROM dbo.GsT GROUP BY ROLLUP (B, A)")]
    [InlineData("SELECT A, C, D, COUNT(*) AS n FROM dbo.GsT GROUP BY ROLLUP (A, C, D)")]
    [InlineData("SELECT A, C, D, COUNT(*) AS n FROM dbo.GsT GROUP BY CUBE (A, C, D)")]
    [InlineData("SELECT A, C, D, E, COUNT(*) AS n FROM dbo.GsT GROUP BY ROLLUP (A, C, D, E)")]
    [InlineData("SELECT B, C, D, COUNT(*) AS n FROM dbo.GsT GROUP BY CUBE (B, C, D)")]
    [InlineData("SELECT A, C, D, E, COUNT(*) AS n FROM dbo.GsT GROUP BY GROUPING SETS ((A), (C), (D), (E), ())")]
    [InlineData("SELECT A, C, D, E, COUNT(*) AS n FROM dbo.GsT GROUP BY CUBE (A, C, D, E)")]
    [InlineData("SELECT D, E, COUNT(*) AS n FROM dbo.GsT WHERE C = 3 GROUP BY ROLLUP (D, E)")]
    [InlineData("SELECT D, E, COUNT(*) AS n FROM dbo.GsT WHERE C = 3 GROUP BY CUBE (D, E)")]
    public async Task GroupingSetsMatchServer(string sql)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var server = await JoinEstimateParityOracleTests.ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE, USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_170'));");
        var ours = JoinEstimateParityOracleTests.OurJoinRows(sql, catalog, CardinalityModelOptions.New(170));
        Assert.True(
            ours >= server * (1.0 - ShowplanRelativePrecision) - 1e-6 && ours <= server * (1.0 + ShowplanRelativePrecision) + 1e-6,
            $"{sql} server={server} ours={ours}");
    }

    [Theory]
    [InlineData("SELECT A, B, COUNT(*) AS n FROM dbo.GsT GROUP BY A, ROLLUP (B)")]
    [InlineData("SELECT A, B, C, COUNT(*) AS n FROM dbo.GsT GROUP BY ROLLUP ((A, B), C)")]
    [InlineData("SELECT A, B, COUNT(*) AS n FROM dbo.GsT GROUP BY GROUPING SETS (ROLLUP (A, B))")]
    [InlineData("SELECT A + 1 AS x, B, COUNT(*) AS n FROM dbo.GsT GROUP BY ROLLUP (A + 1, B)")]
    public async Task GroupingSetShapesBeyondThePlainColumnListsAreDeclined(string sql)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var server = await JoinEstimateParityOracleTests.ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE, USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_170'));");
        Assert.True(server > 0.0);
        var declined = Assert.Throws<InvalidOperationException>(() => JoinEstimateParityOracleTests.OurJoinRows(sql, catalog, CardinalityModelOptions.New(170)));
        Assert.False(string.IsNullOrEmpty(declined.Message));
    }
}
