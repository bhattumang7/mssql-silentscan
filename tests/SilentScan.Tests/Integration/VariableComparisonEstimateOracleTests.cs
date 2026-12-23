using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class VariableComparisonEstimateOracleTests : IAsyncLifetime
{
    private const double ShowplanRelativePrecision = 2e-5;
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;
    private readonly string _databaseName = $"{nameof(VariableComparisonEstimateOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.VC (Id INT IDENTITY PRIMARY KEY, x INT NOT NULL, n INT NULL, u INT NOT NULL UNIQUE);
            WITH v AS (SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS r FROM sys.all_columns a CROSS JOIN sys.all_columns b)
            INSERT dbo.VC (x, n, u) SELECT r % 8, CASE WHEN r % 4 = 0 THEN NULL ELSE r % 5 END, r FROM v;
            CREATE STATISTICS s_VC_x ON dbo.VC (x) WITH FULLSCAN;
            CREATE STATISTICS s_VC_n ON dbo.VC (n) WITH FULLSCAN;
            UPDATE STATISTICS dbo.VC WITH FULLSCAN;
            CREATE TABLE dbo.VB (Id INT IDENTITY PRIMARY KEY, a BIT NOT NULL, b BIT NULL, c BIT NOT NULL);
            WITH v AS (SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS r FROM sys.all_columns a CROSS JOIN sys.all_columns b)
            INSERT dbo.VB (a, b, c) SELECT 0, 0, 0 FROM v;
            CREATE STATISTICS s_VB_a ON dbo.VB (a) WITH FULLSCAN;
            CREATE STATISTICS s_VB_b ON dbo.VB (b) WITH FULLSCAN;
            CREATE STATISTICS s_VB_c ON dbo.VB (c) WITH FULLSCAN;
            """,
            _databaseName);
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    [Theory]
    [InlineData("x = @v")]
    [InlineData("x <> @v")]
    [InlineData("x < @v")]
    [InlineData("x >= @v")]
    [InlineData("x BETWEEN @v AND @w")]
    [InlineData("x IN (@v, @w)")]
    [InlineData("x NOT IN (@v, @w)")]
    [InlineData("x IS DISTINCT FROM @v")]
    [InlineData("n = @v")]
    [InlineData("n <> @v")]
    [InlineData("n < @v")]
    [InlineData("n BETWEEN @v AND @w")]
    [InlineData("n IS NOT DISTINCT FROM @v")]
    [InlineData("n IS DISTINCT FROM @v")]
    [InlineData("n IN (@v, @w)")]
    [InlineData("n NOT IN (@v, @w)")]
    [InlineData("NOT (x = @v)")]
    [InlineData("NOT (n = @v)")]
    [InlineData("NOT (x < @v)")]
    [InlineData("u = @v")]
    [InlineData("u <> @v")]
    public async Task NewEstimatorComparisonsWithAVariableMatchTheServer(string predicate)
    {
        var connectionString = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var query = $"DECLARE @v INT = 3, @w INT = 5; SELECT Id FROM dbo.VC WHERE {predicate}";

        var server = await JoinEstimateParityOracleTests.ServerRowsAsync(connectionString, $"{query};");
        var ours = JoinEstimateParityOracleTests.OurJoinRows(query, catalog, CardinalityModelOptions.New(170));

        Assert.True(Math.Abs(ours - server) <= server * ShowplanRelativePrecision, $"{query} server={server} ours={ours}");
    }

    [Theory]
    [InlineData("x <> @v")]
    [InlineData("n <> @v")]
    [InlineData("x < @v")]
    [InlineData("n < @v")]
    [InlineData("n BETWEEN @v AND @w")]
    [InlineData("n = @v")]
    [InlineData("n IS NOT DISTINCT FROM @v")]
    [InlineData("n IS DISTINCT FROM @v")]
    [InlineData("NOT (x = @v)")]
    [InlineData("NOT (n = @v)")]
    [InlineData("NOT (x < @v)")]
    [InlineData("n IN (@v, @w)")]
    [InlineData("n NOT IN (@v, @w)")]
    [InlineData("u = @v")]
    [InlineData("n <> @v AND x <> @w")]
    [InlineData("n <> @v AND n <> @w")]
    [InlineData("n <> @v AND x = 1")]
    [InlineData("n <> @v AND x = @w")]
    [InlineData("n <> @v AND x < @w")]
    [InlineData("NOT (n = @v) AND x = 1")]
    [InlineData("n NOT IN (@v, @w) AND x = 1")]
    [InlineData("n NOT IN (1, @v) AND x = 1")]
    [InlineData("n IS DISTINCT FROM @v AND x <> @w")]
    [InlineData("n IS NOT DISTINCT FROM @v AND x <> @w")]
    public async Task LegacyEstimatorComparisonsWithAVariableMatchTheServer(string predicate)
    {
        var connectionString = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var query = $"DECLARE @v INT = 3, @w INT = 5; SELECT Id FROM dbo.VC WHERE {predicate}";

        var server = await JoinEstimateParityOracleTests.ServerRowsAsync(
            connectionString,
            $"{query} OPTION (USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION'));");
        var ours = JoinEstimateParityOracleTests.OurJoinRows(query, catalog, CardinalityModelOptions.Legacy(170));

        Assert.True(Math.Abs(ours - server) <= server * ShowplanRelativePrecision, $"{query} server={server} ours={ours}");
    }

    [Theory]
    [InlineData("SELECT x, COUNT(*) FROM dbo.VC GROUP BY x HAVING COUNT(*) <> @v AND SUM(n) <> @w")]
    [InlineData("SELECT a.Id FROM dbo.VC a JOIN dbo.VC b ON a.Id = b.Id WHERE a.x <> @v AND b.n <> @w")]
    [InlineData("SELECT a.Id FROM dbo.VC a JOIN dbo.VC b ON a.Id = b.Id WHERE CHECKSUM(a.x, b.u) = @v AND CHECKSUM(a.u, b.x) = @w")]
    [InlineData("SELECT a.Id FROM dbo.VC a WHERE EXISTS (SELECT 1 FROM dbo.VC b WHERE b.Id = a.Id AND CHECKSUM(a.x, b.u) = @v AND CHECKSUM(a.u, b.x) = @w)")]
    [InlineData("SELECT a.Id FROM dbo.VC a WHERE EXISTS (SELECT 1 FROM dbo.VC b WHERE b.Id = a.Id AND CHECKSUM(a.x, b.u) = @v AND CHECKSUM(a.u, b.x) = @w) AND a.x = 1")]
    [InlineData("SELECT a.Id FROM dbo.VC a WHERE NOT EXISTS (SELECT 1 FROM dbo.VC b WHERE b.Id = a.Id AND CHECKSUM(a.x, b.u) = @v AND CHECKSUM(a.u, b.x) = @w)")]
    [InlineData("SELECT a.Id FROM dbo.VC a JOIN dbo.VC b ON a.Id = b.Id AND CHECKSUM(a.x, b.u) = @v")]
    [InlineData("SELECT a.Id FROM dbo.VC a JOIN dbo.VC b ON a.Id = b.Id AND CHECKSUM(a.x, b.u) = @v AND CHECKSUM(a.u, b.x) = @w")]
    [InlineData("SELECT a.Id FROM dbo.VC a JOIN dbo.VC b ON a.Id = b.Id WHERE CHECKSUM(a.x, b.u) = @v")]
    [InlineData("SELECT a.Id FROM dbo.VC a WHERE EXISTS (SELECT 1 FROM dbo.VC b WHERE b.Id = a.Id AND CHECKSUM(a.x, b.u) = @v)")]
    public async Task LegacyCountedGuessesAboveLeavesMatchTheServer(string statement)
    {
        var connectionString = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var query = $"DECLARE @v INT = 3, @w INT = 5; {statement}";

        var server = await JoinEstimateParityOracleTests.ServerRowsAsync(
            connectionString,
            $"{query} OPTION (USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION'));");
        var ours = JoinEstimateParityOracleTests.OurJoinRows(query, catalog, CardinalityModelOptions.Legacy(170));

        Assert.True(Math.Abs(ours - server) <= server * ShowplanRelativePrecision, $"{query} server={server} ours={ours}");
    }

    [Theory]
    [InlineData("a = @v")]
    [InlineData("b = @v")]
    [InlineData("a <> @v")]
    [InlineData("b <> @v")]
    [InlineData("a IS DISTINCT FROM @v")]
    [InlineData("a = c")]
    public async Task LegacyEstimatorBitComparisonsMatchTheServer(string predicate)
    {
        var connectionString = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var query = $"DECLARE @v BIT = 1; SELECT Id FROM dbo.VB WHERE {predicate}";

        var server = await JoinEstimateParityOracleTests.ServerRowsAsync(
            connectionString,
            $"{query} OPTION (USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION'));");
        var ours = JoinEstimateParityOracleTests.OurJoinRows(query, catalog, CardinalityModelOptions.Legacy(170));

        Assert.True(Math.Abs(ours - server) <= server * ShowplanRelativePrecision, $"{query} server={server} ours={ours}");
    }
}
