using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class FilteredStatisticsConsumptionOracleTests : IAsyncLifetime
{
    private const double RelativePrecision = 2e-5;

    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private readonly string _databaseName = $"{nameof(FilteredStatisticsConsumptionOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);
        await new ScriptDeployer(Options).DeployAsync(
            """
            ALTER DATABASE CURRENT SET AUTO_UPDATE_STATISTICS OFF;
            ALTER DATABASE CURRENT SET AUTO_CREATE_STATISTICS OFF;
            GO
            CREATE TABLE dbo.T (K INT NOT NULL, Cat INT NOT NULL, Other INT NOT NULL, Ci VARCHAR(12) NOT NULL, Cs VARCHAR(12) COLLATE Latin1_General_CS_AS NOT NULL);
            GO
            WITH N AS (SELECT TOP (4000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT dbo.T SELECT CASE WHEN n % 5 = 0 THEN n % 40 ELSE n % 400 END, n % 5, n % 13,
                CASE WHEN n % 5 = 0 THEN 'abc' WHEN n % 5 = 1 THEN 'ABC' ELSE CONCAT('x', n % 7) END,
                CASE WHEN n % 5 = 0 THEN 'abc' WHEN n % 5 = 1 THEN 'ABC' ELSE CONCAT('x', n % 7) END FROM N;
            CREATE STATISTICS ST_Cat ON dbo.T (Cat) WITH FULLSCAN;
            CREATE STATISTICS ST_K ON dbo.T (K) WITH FULLSCAN;
            CREATE STATISTICS ST_Other ON dbo.T (Other) WITH FULLSCAN;
            CREATE STATISTICS ST_Ci ON dbo.T (Ci) WITH FULLSCAN;
            CREATE STATISTICS ST_F_K ON dbo.T (K) WHERE Cat = 0 WITH FULLSCAN;
            CREATE STATISTICS ST_F_Other ON dbo.T (Other) WHERE Cat = 2 AND K > 100 WITH FULLSCAN;
            CREATE STATISTICS ST_F_KCi ON dbo.T (K) WHERE Ci = 'abc' WITH FULLSCAN;
            CREATE STATISTICS ST_Cs ON dbo.T (Cs) WITH FULLSCAN;
            CREATE STATISTICS ST_F_KCs ON dbo.T (K) WHERE Cs = 'abc' WITH FULLSCAN;
            GO
            """,
            _databaseName);
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    [Theory]
    [InlineData("t.Cat = 0 AND t.K = 5")]
    [InlineData("t.K = 5 AND t.Cat = 0")]
    [InlineData("t.Cat = 0 AND t.K = 5 AND t.Other = 3")]
    [InlineData("t.Cat = 2 AND t.K > 100 AND t.Other = 3")]
    [InlineData("t.Cat = 0 AND t.K = 5 AND t.Other > 3")]
    [InlineData("t.Cat = 0 AND t.K BETWEEN 1 AND 30 AND t.Other BETWEEN 2 AND 5")]
    [InlineData("t.Cat = 0 AND t.K = 5 AND t.Other = 3 AND t.Cs = 'x1'")]
    [InlineData("t.Cat = 0 AND t.K > 5 AND t.K < 30 AND t.Other = 3")]
    [InlineData("t.Cat = 0 AND t.K IN (5, 6)")]
    [InlineData("t.Cat = 0 AND t.K = 5 AND t.Ci LIKE 'x%'")]
    [InlineData("t.Cat = 0 AND t.K = 5 AND (t.Other = 3 OR t.Other = 4)")]
    [InlineData("t.Cat = 0 AND t.K = 5 AND t.Ci LIKE 'x%' AND t.Cs LIKE 'x%'")]
    [InlineData("t.Cat = 0 AND t.K = 5 AND (t.Other = 3 OR t.Cs = 'x1')")]
    [InlineData("t.Cat = 0 AND t.K = 5 AND (t.K < 10 OR t.Other = 3)")]
    [InlineData("t.Cat = 0 AND t.K = 5 AND t.Ci LIKE 'abc'")]
    [InlineData("t.Cat = 0 AND t.K = 5 AND t.Ci NOT LIKE 'x%'")]
    [InlineData("t.K = 5 AND t.Ci LIKE 'x%'")]
    [InlineData("t.Cat = 1 AND t.K = 5")]
    [InlineData("t.Cat < 1 AND t.K = 5")]
    [InlineData("t.Cat = 0 AND t.K = 5 AND t.Ci = 'abc'")]
    [InlineData("t.Ci = 'abc' AND t.K = 5")]
    [InlineData("t.Ci = 'ABC' AND t.K = 5")]
    [InlineData("t.Cs = 'abc' AND t.K = 5")]
    [InlineData("t.Cs = 'ABC' AND t.K = 5")]
    [InlineData("t.Cs > 'abc' AND t.K = 5")]
    public async Task FilteredStatisticsEstimateMatchesServerOrDeclines(string predicate)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var sql = $"SELECT 1 AS c FROM dbo.T t WHERE {predicate}";
        var server = await JoinEstimateParityOracleTests.ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE);");
        double ours;
        try
        {
            ours = JoinEstimateParityOracleTests.OurJoinRows(sql, catalog, CardinalityModelOptions.From(catalog));
        }
        catch (InvalidOperationException)
        {
            return;
        }

        Assert.InRange(ours, server * (1.0 - RelativePrecision) - 0.01, server * (1.0 + RelativePrecision) + 0.01);
    }
}
