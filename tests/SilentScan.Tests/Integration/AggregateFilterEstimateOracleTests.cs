using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

public sealed class AggregateFilterEstimateDatabase : IAsyncLifetime
{
    public static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    public string DatabaseName { get; } = $"{nameof(AggregateFilterEstimateOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(DatabaseName);
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.AF_S (Id INT IDENTITY PRIMARY KEY, g INT NOT NULL, x INT NOT NULL, n INT NULL);
            WITH v AS (SELECT TOP (200) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS r FROM sys.all_columns)
            INSERT dbo.AF_S (g, x, n) SELECT (r - 1) % 100, r % 10, CASE WHEN r % 4 = 0 THEN NULL ELSE r % 7 END FROM v;
            CREATE STATISTICS s_AF_S_g ON dbo.AF_S (g) WITH FULLSCAN;
            CREATE STATISTICS s_AF_S_x ON dbo.AF_S (x) WITH FULLSCAN;
            CREATE STATISTICS s_AF_S_n ON dbo.AF_S (n) WITH FULLSCAN;
            GO
            CREATE TABLE dbo.AF_B (Id INT IDENTITY PRIMARY KEY, g INT NOT NULL, x INT NOT NULL);
            WITH v AS (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS r FROM sys.all_columns a CROSS JOIN sys.all_columns b)
            INSERT dbo.AF_B (g, x) SELECT r % 100, r % 1000 FROM v;
            CREATE STATISTICS s_AF_B_g ON dbo.AF_B (g) WITH FULLSCAN;
            CREATE STATISTICS s_AF_B_x ON dbo.AF_B (x) WITH FULLSCAN;
            """,
            DatabaseName);
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(DatabaseName);
}

[Trait("Category", "Oracle")]
public sealed class AggregateFilterEstimateOracleTests(AggregateFilterEstimateDatabase database)
    : IClassFixture<AggregateFilterEstimateDatabase>
{
    private const double ShowplanRelativePrecision = 2e-5;

    private static readonly string[] Filters =
    [
        "COUNT(*) > 2",
        "COUNT(*) = 1",
        "COUNT(x) > 2",
        "COUNT_BIG(*) > 2",
        "SUM(x) > 10",
        "SUM(x) = 10",
        "AVG(x) > 4",
        "AVG(x) = 4",
        "MIN(x) > 3",
        "MIN(x) = 0",
        "MAX(x) > 5",
        "MAX(x) < 500",
    ];

    public static TheoryData<string, bool> Cases()
    {
        var cases = new TheoryData<string, bool>();
        foreach (var table in new[] { "dbo.AF_S", "dbo.AF_B" })
        {
            foreach (var filter in Filters)
            {
                var query = $"SELECT g FROM {table} GROUP BY g HAVING {filter}";
                cases.Add(query, false);
                cases.Add(query, true);
            }
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task AggregateFilterEstimatesMatchTheServer(string query, bool legacy)
    {
        var connectionString = AggregateFilterEstimateDatabase.Options.BuildConnectionString(database.DatabaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var (model, option) = legacy
            ? (CardinalityModelOptions.Legacy(170), "OPTION (RECOMPILE, USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION'))")
            : (CardinalityModelOptions.New(170), "OPTION (RECOMPILE)");

        var server = await JoinEstimateParityOracleTests.ServerRowsAsync(connectionString, $"{query} {option};");
        double ours;
        try
        {
            ours = JoinEstimateParityOracleTests.OurJoinRows(query, catalog, model);
        }
        catch (InvalidOperationException error)
        {
            Assert.Fail($"{query} legacy={legacy} server={server} declined={error.Message}");
            return;
        }

        Assert.True(Math.Abs(ours - server) <= server * ShowplanRelativePrecision, $"{query} legacy={legacy} server={server} ours={ours}");
    }
}
