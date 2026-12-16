using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class OrIntervalUnionOracleTests : IAsyncLifetime
{
    private const double RelativePrecision = 2e-5;

    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private readonly string _databaseName = $"{nameof(OrIntervalUnionOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);
        await new ScriptDeployer(Options).DeployAsync(
            """
            ALTER DATABASE CURRENT SET AUTO_UPDATE_STATISTICS OFF;
            ALTER DATABASE CURRENT SET AUTO_CREATE_STATISTICS OFF;
            GO
            CREATE TABLE dbo.T (I INT NOT NULL, V VARCHAR(12) NOT NULL);
            GO
            WITH N AS (SELECT TOP (3000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT dbo.T SELECT (n * 7) % 997, CONCAT(IIF(n % 2 = 0, CHAR(65 + n % 23), CHAR(97 + n % 23)), CHAR(97 + (n / 26) % 26), RIGHT(CONCAT('00', n % 97), 2)) FROM N;
            CREATE STATISTICS ST_I ON dbo.T (I) WITH FULLSCAN;
            CREATE STATISTICS ST_V ON dbo.T (V) WITH FULLSCAN;
            GO
            """,
            _databaseName);
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    [Theory]
    [InlineData("t.I > 100 AND t.I < 300 OR t.I > 600 AND t.I < 800")]
    [InlineData("t.I < 100 OR t.I > 900")]
    [InlineData("t.I BETWEEN 100 AND 300 OR t.I BETWEEN 600 AND 800")]
    [InlineData("t.I >= 100 AND t.I < 300 OR t.I > 600 AND t.I <= 800")]
    [InlineData("t.V > 'Aa' AND t.V < 'Dd' OR t.V > 'Pp' AND t.V < 'Tt'")]
    [InlineData("t.V BETWEEN 'Aa' AND 'Dd' OR t.V BETWEEN 'Pp' AND 'Tt'")]
    [InlineData("t.V < 'Cc' OR t.V > 'Rr'")]
    [InlineData("t.I > 100 AND t.I < 400 OR t.I > 300 AND t.I < 600")]
    [InlineData("t.I > 100 AND t.I < 300 OR t.I > 400 AND t.I < 500 OR t.I > 600 AND t.I < 800")]
    [InlineData("t.I > 100 AND t.I < 300 OR t.I = 500")]
    [InlineData("t.I > 100 AND t.I < 300 OR t.I > 600")]
    [InlineData("t.I > 100 AND t.I < 300 OR t.V > 'Pp' AND t.V < 'Tt'")]
    [InlineData("t.V > 'Aa' AND t.V < 'Dd' OR t.V > 'Cc' AND t.V < 'Tt'")]
    [InlineData("t.I > 300 AND t.I < 100 OR t.I > 600 AND t.I < 800")]
    public async Task OrOfIntervalsMatchesServerOrDeclines(string predicate)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var sql = $"SELECT 1 AS c FROM dbo.T t WHERE {predicate}";
        var server = await JoinEstimateParityOracleTests.ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE);");
        double ours;
        try
        {
            ours = JoinEstimateParityOracleTests.OurJoinRows(sql, catalog, SilentScan.Core.Optimizer.Cardinality.CardinalityModelOptions.From(catalog));
        }
        catch (InvalidOperationException)
        {
            return;
        }

        Assert.InRange(ours, server * (1.0 - RelativePrecision) - 0.01, server * (1.0 + RelativePrecision) + 0.01);
    }
}
