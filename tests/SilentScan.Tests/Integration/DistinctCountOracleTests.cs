using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

public sealed class DistinctCountDatabase : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    public string Name { get; } = $"DistinctCount_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(Name);
        await new ScriptDeployer(Options).DeployAsync("""
            CREATE TABLE dbo.DcFull (A INT NOT NULL, B INT NOT NULL, C INT NOT NULL, D INT NOT NULL, N INT NULL);
            CREATE TABLE dbo.DcPart (A INT NOT NULL, B INT NOT NULL, C INT NOT NULL, D INT NOT NULL, N INT NULL);
            CREATE TABLE dbo.DcNone (A INT NOT NULL, B INT NOT NULL, C INT NOT NULL, D INT NOT NULL, N INT NULL);
            GO
            INSERT dbo.DcFull SELECT n % 40, (n % 40) % 8, n % 5, n % 11, CASE WHEN n % 10 = 0 THEN NULL ELSE n % 30 END FROM (SELECT TOP (3000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) t;
            INSERT dbo.DcPart SELECT n % 50, (n % 50) % 10, n % 6, n % 7, CASE WHEN n % 8 = 0 THEN NULL ELSE n % 20 END FROM (SELECT TOP (2000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) t;
            INSERT dbo.DcNone SELECT n % 25, n % 9, n % 4, n % 13, CASE WHEN n % 6 = 0 THEN NULL ELSE n % 15 END FROM (SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) t;
            GO
            CREATE STATISTICS S_Full_A ON dbo.DcFull (A) WITH FULLSCAN;
            CREATE STATISTICS S_Full_B ON dbo.DcFull (B) WITH FULLSCAN;
            CREATE STATISTICS S_Full_C ON dbo.DcFull (C) WITH FULLSCAN;
            CREATE STATISTICS S_Full_D ON dbo.DcFull (D) WITH FULLSCAN;
            CREATE STATISTICS S_Full_N ON dbo.DcFull (N) WITH FULLSCAN;
            CREATE STATISTICS S_Full_ABCD ON dbo.DcFull (A, B, C, D) WITH FULLSCAN;
            CREATE STATISTICS S_Part_A ON dbo.DcPart (A) WITH FULLSCAN;
            CREATE STATISTICS S_Part_B ON dbo.DcPart (B) WITH FULLSCAN;
            CREATE STATISTICS S_Part_C ON dbo.DcPart (C) WITH FULLSCAN;
            CREATE STATISTICS S_Part_D ON dbo.DcPart (D) WITH FULLSCAN;
            CREATE STATISTICS S_Part_N ON dbo.DcPart (N) WITH FULLSCAN;
            CREATE STATISTICS S_Part_AB ON dbo.DcPart (A, B) WITH FULLSCAN;
            CREATE STATISTICS S_None_A ON dbo.DcNone (A) WITH FULLSCAN;
            CREATE STATISTICS S_None_B ON dbo.DcNone (B) WITH FULLSCAN;
            CREATE STATISTICS S_None_C ON dbo.DcNone (C) WITH FULLSCAN;
            CREATE STATISTICS S_None_D ON dbo.DcNone (D) WITH FULLSCAN;
            CREATE STATISTICS S_None_N ON dbo.DcNone (N) WITH FULLSCAN;
            """, Name);
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(Name);
}

[Trait("Category", "Oracle")]
public sealed class DistinctCountOracleTests(DistinctCountDatabase database) : IClassFixture<DistinctCountDatabase>
{
    private const double ShowplanRelativePrecision = 2e-5;
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    public static TheoryData<string, int> Cases()
    {
        string[] queries =
        [
            "SELECT A, B, C, COUNT(*) AS n FROM dbo.DcFull GROUP BY A, B, C",
            "SELECT A, B, C, D, COUNT(*) AS n FROM dbo.DcFull GROUP BY A, B, C, D",
            "SELECT A, B, C, COUNT(*) AS n FROM dbo.DcPart GROUP BY A, B, C",
            "SELECT A, B, C, D, COUNT(*) AS n FROM dbo.DcPart GROUP BY A, B, C, D",
            "SELECT A, B, C, COUNT(*) AS n FROM dbo.DcNone GROUP BY A, B, C",
            "SELECT A, B, N, COUNT(*) AS n FROM dbo.DcPart GROUP BY A, B, N",
            "SELECT A, B, COUNT(*) AS n FROM dbo.DcPart WHERE A < 20 GROUP BY A, B",
            "SELECT B, C, COUNT(*) AS n FROM dbo.DcPart WHERE D = 3 GROUP BY B, C",
            "SELECT A, C, COUNT(*) AS n FROM dbo.DcFull WHERE A < 10 AND C < 3 GROUP BY A, C",
            "SELECT 1 AS c FROM dbo.DcFull f JOIN dbo.DcPart p ON f.A = p.A AND f.B = p.B AND f.C = p.C",
            "SELECT 1 AS c FROM dbo.DcPart p JOIN dbo.DcNone n ON p.A = n.A AND p.B = n.B AND p.C = n.C AND p.D = n.D",
            "SELECT 1 AS c FROM dbo.DcPart p JOIN dbo.DcNone n ON p.A = n.A AND p.N = n.N",
            "SELECT 1 AS c FROM dbo.DcFull f WHERE EXISTS (SELECT 1 FROM dbo.DcPart p WHERE f.A = p.A AND f.B = p.B AND f.C = p.C)",
            "SELECT 1 AS c FROM dbo.DcPart p WHERE EXISTS (SELECT 1 FROM dbo.DcNone n WHERE p.A = n.A AND p.N = n.N)",
            "SELECT 1 AS c FROM dbo.DcPart p WHERE NOT EXISTS (SELECT 1 FROM dbo.DcNone n WHERE p.A = n.A AND p.B = n.B AND n.C = 1)",
        ];

        return AtEveryLevel(queries);
    }

    public static TheoryData<string, int> SemiJoinCases()
    {
        string[] queries =
        [
            "SELECT 1 AS c FROM dbo.DcPart p WHERE EXISTS (SELECT 1 FROM dbo.DcNone n WHERE p.A = n.A AND p.B = n.B)",
            "SELECT 1 AS c FROM dbo.DcPart p WHERE p.D < 5 AND EXISTS (SELECT 1 FROM dbo.DcNone n WHERE p.A = n.A AND p.B = n.B)",
            "SELECT 1 AS c FROM dbo.DcPart p WHERE EXISTS (SELECT 1 FROM dbo.DcNone n WHERE p.A = n.A AND p.B = n.B AND n.D < 5)",
            "SELECT 1 AS c FROM dbo.DcPart p WHERE EXISTS (SELECT 1 FROM dbo.DcNone n WHERE p.A = n.A AND p.B = n.B AND p.C = n.C)",
            "SELECT 1 AS c FROM dbo.DcPart p WHERE p.D < 5 AND EXISTS (SELECT 1 FROM dbo.DcNone n WHERE p.A = n.A AND p.B = n.B AND p.C = n.C)",
            "SELECT 1 AS c FROM dbo.DcPart p WHERE EXISTS (SELECT 1 FROM dbo.DcNone n WHERE p.A = n.A AND p.B = n.B AND p.C = n.C AND n.D < 5)",
            "SELECT 1 AS c FROM dbo.DcPart p WHERE NOT EXISTS (SELECT 1 FROM dbo.DcNone n WHERE p.A = n.A AND p.B = n.B)",
            "SELECT 1 AS c FROM dbo.DcPart p WHERE p.D < 5 AND NOT EXISTS (SELECT 1 FROM dbo.DcNone n WHERE p.A = n.A AND p.B = n.B)",
            "SELECT 1 AS c FROM dbo.DcPart p WHERE NOT EXISTS (SELECT 1 FROM dbo.DcNone n WHERE p.A = n.A AND p.B = n.B AND n.D < 5)",
            "SELECT 1 AS c FROM dbo.DcPart p WHERE NOT EXISTS (SELECT 1 FROM dbo.DcNone n WHERE p.A = n.A AND p.B = n.B AND p.C = n.C)",
            "SELECT 1 AS c FROM dbo.DcPart p WHERE p.D < 5 AND NOT EXISTS (SELECT 1 FROM dbo.DcNone n WHERE p.A = n.A AND p.B = n.B AND p.C = n.C)",
            "SELECT 1 AS c FROM dbo.DcPart p WHERE NOT EXISTS (SELECT 1 FROM dbo.DcNone n WHERE p.A = n.A AND p.B = n.B AND p.C = n.C AND n.D < 5)",
            "SELECT 1 AS c FROM dbo.DcPart p WHERE p.A < 30 AND EXISTS (SELECT 1 FROM dbo.DcNone n WHERE p.A = n.A AND p.B = n.B)",
            "SELECT 1 AS c FROM dbo.DcPart p WHERE EXISTS (SELECT 1 FROM dbo.DcNone n WHERE p.A = n.A AND p.B = n.B AND n.A < 12)",
            "SELECT 1 AS c FROM dbo.DcPart p WHERE p.A < 30 AND EXISTS (SELECT 1 FROM dbo.DcNone n WHERE p.A = n.A AND p.B = n.B AND p.C = n.C)",
            "SELECT 1 AS c FROM dbo.DcPart p WHERE EXISTS (SELECT 1 FROM dbo.DcNone n WHERE p.A = n.A AND p.B = n.B AND p.C = n.C AND n.A < 12)",
            "SELECT 1 AS c FROM dbo.DcPart p JOIN dbo.DcNone n ON p.C = n.C AND p.D = n.D WHERE EXISTS (SELECT 1 FROM dbo.DcFull f WHERE p.A = f.A AND p.B = f.B)",
        ];

        return AtEveryLevel(queries);
    }

    public static TheoryData<string, int> FilteredAntiJoinCases()
    {
        string[] queries =
        [
            "SELECT 1 AS c FROM dbo.DcPart p WHERE p.A < 30 AND NOT EXISTS (SELECT 1 FROM dbo.DcNone n WHERE p.A = n.A AND p.B = n.B)",
            "SELECT 1 AS c FROM dbo.DcPart p WHERE NOT EXISTS (SELECT 1 FROM dbo.DcNone n WHERE p.A = n.A AND p.B = n.B AND n.A < 12)",
            "SELECT 1 AS c FROM dbo.DcPart p WHERE p.A < 30 AND NOT EXISTS (SELECT 1 FROM dbo.DcNone n WHERE p.A = n.A AND p.B = n.B AND p.C = n.C)",
            "SELECT 1 AS c FROM dbo.DcPart p WHERE NOT EXISTS (SELECT 1 FROM dbo.DcNone n WHERE p.A = n.A AND p.B = n.B AND p.C = n.C AND n.A < 12)",
        ];

        return AtEveryLevel(queries);
    }

    private static TheoryData<string, int> AtEveryLevel(string[] queries)
    {
        var cases = new TheoryData<string, int>();
        foreach (var level in new[] { 120, 150, 170 })
        {
            foreach (var query in queries)
            {
                cases.Add(query, level);
            }
        }

        return cases;
    }

    [Theory]
    [InlineData("SELECT 1 AS c FROM dbo.DcPart p JOIN dbo.DcNone n ON p.A = n.A AND p.B = n.B WHERE p.C < 3 AND n.A < 12", 120)]
    [InlineData("SELECT 1 AS c FROM dbo.DcPart p JOIN dbo.DcNone n ON p.A = n.A AND p.B = n.B WHERE n.A < 12", 120)]
    [InlineData("SELECT 1 AS c FROM dbo.DcPart p JOIN dbo.DcNone n ON p.A = n.A AND p.B = n.B WHERE p.C < 3", 120)]
    [InlineData("SELECT 1 AS c FROM dbo.DcPart p WHERE p.A < 30 AND EXISTS (SELECT 1 FROM dbo.DcNone n WHERE p.A = n.A AND p.B = n.B)", 120)]
    [InlineData("SELECT 1 AS c FROM dbo.DcPart p JOIN dbo.DcNone n ON p.A = n.A AND p.B = n.B WHERE p.C < 3 AND n.A < 12", 150)]
    [InlineData("SELECT 1 AS c FROM dbo.DcPart p JOIN dbo.DcNone n ON p.A = n.A AND p.B = n.B WHERE n.A < 12", 150)]
    [InlineData("SELECT 1 AS c FROM dbo.DcPart p JOIN dbo.DcNone n ON p.A = n.A AND p.B = n.B WHERE p.C < 3", 150)]
    [InlineData("SELECT 1 AS c FROM dbo.DcPart p WHERE p.A < 30 AND EXISTS (SELECT 1 FROM dbo.DcNone n WHERE p.A = n.A AND p.B = n.B)", 150)]
    [InlineData("SELECT 1 AS c FROM dbo.DcPart p JOIN dbo.DcNone n ON p.A = n.A AND p.B = n.B WHERE p.C < 3 AND n.A < 12", 170)]
    [InlineData("SELECT 1 AS c FROM dbo.DcPart p JOIN dbo.DcNone n ON p.A = n.A AND p.B = n.B WHERE n.A < 12", 170)]
    [InlineData("SELECT 1 AS c FROM dbo.DcPart p JOIN dbo.DcNone n ON p.A = n.A AND p.B = n.B WHERE p.C < 3", 170)]
    [InlineData("SELECT 1 AS c FROM dbo.DcPart p WHERE p.A < 30 AND EXISTS (SELECT 1 FROM dbo.DcNone n WHERE p.A = n.A AND p.B = n.B)", 170)]
    public Task FilteredMultiColumnJoinEstimateMatchesServer(string sql, int level) => AssertEstimateMatchesAsync(sql, level);

    [Theory]
    [MemberData(nameof(Cases))]
    public Task DistinctCountEstimateMatchesServer(string sql, int level) => AssertEstimateMatchesAsync(sql, level);

    [Theory]
    [MemberData(nameof(SemiJoinCases))]
    public Task MultiColumnSemiJoinEstimateMatchesServer(string sql, int level) => AssertEstimateMatchesAsync(sql, level);

    [Theory(Skip = "An anti join with a filtered join column is declined until the distinct context code is ported")]
    [MemberData(nameof(FilteredAntiJoinCases))]
    public Task FilteredMultiColumnAntiJoinEstimateMatchesServer(string sql, int level) => AssertEstimateMatchesAsync(sql, level);

    private async Task AssertEstimateMatchesAsync(string sql, int level)
    {
        var connStr = Options.BuildConnectionString(database.Name);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var server = await JoinEstimateParityOracleTests.ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE, USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_{level}'));");
        double ours;
        try
        {
            ours = JoinEstimateParityOracleTests.OurJoinRows(sql, catalog, CardinalityModelOptions.New(level));
        }
        catch (InvalidOperationException e)
        {
            Assert.Fail($"{sql} level={level} server={server} declined: {e.Message}");
            return;
        }

        Assert.True(
            ours >= server * (1.0 - ShowplanRelativePrecision) - 1e-6 && ours <= server * (1.0 + ShowplanRelativePrecision) + 1e-6,
            $"{sql} level={level} server={server} ours={ours}");
    }
}
