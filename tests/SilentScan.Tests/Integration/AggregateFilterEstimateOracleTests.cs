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
            GO
            CREATE TABLE dbo.AF_P (Id INT IDENTITY PRIMARY KEY, g INT NOT NULL, x INT NOT NULL, m DECIMAL(10,2) NOT NULL);
            WITH v AS (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS r FROM sys.all_columns a CROSS JOIN sys.all_columns b)
            INSERT dbo.AF_P (g, x, m) SELECT r % 100, r % 50, (r % 50) * 1.25 FROM v;
            CREATE STATISTICS s_AF_P_g ON dbo.AF_P (g) WITH FULLSCAN;
            CREATE STATISTICS s_AF_P_x ON dbo.AF_P (x) WITH FULLSCAN;
            CREATE STATISTICS s_AF_P_m ON dbo.AF_P (m) WITH FULLSCAN;
            GO
            CREATE TABLE dbo.AF_C (Id INT IDENTITY PRIMARY KEY, v VARCHAR(10) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL);
            WITH v AS (SELECT TOP (100000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS r FROM sys.all_columns a CROSS JOIN sys.all_columns b)
            INSERT dbo.AF_C (v) SELECT CAST(r % 100 AS VARCHAR(10)) FROM v;
            CREATE STATISTICS s_AF_C_v ON dbo.AF_C (v) WITH FULLSCAN;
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
    [InlineData("SELECT g FROM dbo.AF_P GROUP BY g HAVING SUM(x) > 2500")]
    [InlineData("SELECT g FROM dbo.AF_P GROUP BY g HAVING SUM(m) > 3100")]
    [InlineData("SELECT v, COUNT(*) FROM dbo.AF_C GROUP BY v HAVING v = N'5'")]
    [InlineData("SELECT v, COUNT(*) FROM dbo.AF_C GROUP BY v HAVING v = '5'")]
    [InlineData("SELECT v, COUNT(*) FROM dbo.AF_C GROUP BY v HAVING v LIKE '%5'")]
    [InlineData("SELECT v, COUNT(*) FROM dbo.AF_C GROUP BY v HAVING LEN(v) = 1")]
    [InlineData("SELECT v, COUNT(*) FROM dbo.AF_C GROUP BY v HAVING UPPER(v) = '5'")]
    public Task FiltersAboveAGroupByMatchTheServer(string query) => AggregateFilterEstimatesMatchTheServer(query, false);

    [Theory]
    [InlineData("HAVING SUM(x) = @v")]
    [InlineData("HAVING SUM(x) <> @v")]
    [InlineData("HAVING SUM(x) > @v")]
    [InlineData("HAVING COUNT(*) < @v")]
    [InlineData("HAVING SUM(x) BETWEEN @v AND @w")]
    public async Task LegacyFiltersAgainstAVariableMatchTheServer(string having)
    {
        var connectionString = AggregateFilterEstimateDatabase.Options.BuildConnectionString(database.DatabaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var query = $"DECLARE @v INT = 9, @w INT = 20; SELECT g FROM dbo.AF_S GROUP BY g {having} OPTION (USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION'))";

        var server = await JoinEstimateParityOracleTests.ServerRowsAsync(connectionString, $"{query};");
        var ours = JoinEstimateParityOracleTests.OurJoinRows(query, catalog, CardinalityModelOptions.Legacy(170));

        Assert.True(Math.Abs(ours - server) <= server * ShowplanRelativePrecision, $"{query} server={server} ours={ours}");
    }

    [Theory]
    [InlineData("HAVING SUM(x) = @v")]
    [InlineData("HAVING SUM(x) <> @v")]
    [InlineData("HAVING SUM(x) > @v")]
    [InlineData("HAVING SUM(x) <= @v")]
    [InlineData("HAVING SUM(x) BETWEEN @v AND @w")]
    [InlineData("HAVING SUM(x) BETWEEN 3 AND @w")]
    public async Task NewEstimatorFiltersAgainstAVariableMatchTheServer(string having)
    {
        var connectionString = AggregateFilterEstimateDatabase.Options.BuildConnectionString(database.DatabaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var query = $"DECLARE @v INT = 9, @w INT = 20; SELECT g FROM dbo.AF_S GROUP BY g {having}";

        var server = await JoinEstimateParityOracleTests.ServerRowsAsync(connectionString, $"{query};");
        var ours = JoinEstimateParityOracleTests.OurJoinRows(query, catalog, CardinalityModelOptions.New(170));

        Assert.True(Math.Abs(ours - server) <= server * ShowplanRelativePrecision, $"{query} server={server} ours={ours}");
    }

    [Theory]
    [InlineData("HAVING COUNT(*) > SUM(x)", false)]
    [InlineData("HAVING COUNT(*) > SUM(x)", true)]
    [InlineData("HAVING COUNT(*) = SUM(x)", false)]
    [InlineData("HAVING COUNT(*) = SUM(x)", true)]
    [InlineData("HAVING COUNT(*) <> SUM(x)", false)]
    [InlineData("HAVING COUNT(*) <> SUM(x)", true)]
    [InlineData("HAVING COUNT(*) <= SUM(x)", false)]
    [InlineData("HAVING COUNT(*) <= SUM(x)", true)]
    [InlineData("HAVING g = COUNT(*)", false)]
    [InlineData("HAVING g = COUNT(*)", true)]
    [InlineData("HAVING g > SUM(n)", false)]
    [InlineData("HAVING g > SUM(n)", true)]
    public Task FiltersComparingAnAggregateToAColumnMatchTheServer(string having, bool legacy) =>
        AggregateFilterEstimatesMatchTheServer($"SELECT g FROM dbo.AF_S GROUP BY g {having}", legacy);

    [Theory]
    [InlineData("SELECT g FROM dbo.AF_P GROUP BY g HAVING SUM(x) > 2500 AND SUM(m) > 3100")]
    [InlineData("SELECT g FROM dbo.AF_P GROUP BY g HAVING SUM(x) > 2500 OR SUM(m) > 3100")]
    public Task FiltersOnTwoAggregatesMatchTheServer(string query) => AggregateFilterEstimatesMatchTheServer(query, false);

    [Theory]
    [InlineData("d.c > 2 AND d.c < 10")]
    [InlineData("d.c >= 2 AND d.c <= 4")]
    [InlineData("d.c BETWEEN 2 AND 4")]
    [InlineData("d.c < 2 OR d.c > 4")]
    [InlineData("d.c IN (1, 3)")]
    [InlineData("d.c NOT IN (1, 3)")]
    [InlineData("d.c > 2 AND d.c > 3")]
    [InlineData("d.s > 4 AND d.s < 12")]
    [InlineData("d.s < 3 OR d.s > 12")]
    [InlineData("d.s IN (5, 10, 15)")]
    public Task FiltersOnADerivedAggregateColumnMatchTheServer(string predicate) =>
        AggregateFilterEstimatesMatchTheServer(
            $"SELECT d.g FROM (SELECT g, COUNT(*) AS c, SUM(x) AS s FROM dbo.AF_S GROUP BY g) AS d WHERE {predicate}",
            false);

    [Theory]
    [InlineData("HAVING COUNT(*) > 2 AND COUNT(*) < 10")]
    [InlineData("HAVING SUM(x) > 4 AND SUM(x) < 12")]
    [InlineData("HAVING SUM(x) < 3 OR SUM(x) > 12")]
    [InlineData("HAVING SUM(x) IN (5, 10, 15)")]
    public Task SeveralBoundsOnOneAggregateMatchTheServer(string having) =>
        AggregateFilterEstimatesMatchTheServer($"SELECT g FROM dbo.AF_S GROUP BY g {having}", false);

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
