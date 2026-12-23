using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

public sealed class HistogramJoinWalkDatabase : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    public string Name { get; } = $"HistJoinWalk_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(Name);
        await new ScriptDeployer(Options).DeployAsync(HistogramJoinWalkOracleTests.Script(), Name);
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(Name);
}

[Trait("Category", "Oracle")]
public sealed class HistogramJoinWalkOracleTests(HistogramJoinWalkDatabase database) : IClassFixture<HistogramJoinWalkDatabase>, IAsyncLifetime
{
    private const double ShowplanRelativePrecision = 2e-5;
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;
    private readonly string _databaseName = database.Name;

    public Task InitializeAsync() => Task.CompletedTask;

    public Task DisposeAsync() => ShowplanCostOracle.ExecuteAsync(
        Options.BuildConnectionString(_databaseName),
        """
        DECLARE @drop nvarchar(max);
        SELECT @drop = STRING_AGG(CONVERT(nvarchar(max), CONCAT('DROP STATISTICS dbo.', QUOTENAME(OBJECT_NAME(object_id)), '.', QUOTENAME(name), ';')), ' ')
        FROM sys.stats
        WHERE auto_created = 1 AND OBJECTPROPERTY(object_id, 'IsUserTable') = 1;
        EXEC sys.sp_executesql @drop;
        """);

    private static string Pair(string s, string aExpr, int aN, string bExpr, int bN) => $"""
        CREATE TABLE dbo.{s}A (K INT NOT NULL);
        CREATE TABLE dbo.{s}B (K INT NOT NULL);
        GO
        WITH N AS (SELECT TOP ({aN}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.{s}A SELECT {aExpr} FROM N;
        WITH N AS (SELECT TOP ({bN}) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.{s}B SELECT {bExpr} FROM N;
        GO
        CREATE STATISTICS ST_{s}A ON dbo.{s}A (K) WITH FULLSCAN;
        CREATE STATISTICS ST_{s}B ON dbo.{s}B (K) WITH FULLSCAN;
        GO

        """;

    internal static string Script()
    {
        return Pair("Na", "n % 700", 5000, "(n * 7) % 900 + 200", 3000)
            + Pair("Sp", "CASE WHEN n % 5 < 2 THEN 100 ELSE n % 1000 END", 5000, "CASE WHEN n % 10 < 3 THEN 100 ELSE (n * 3) % 1200 END", 3000)
            + Pair("Sk", "CASE WHEN n % 3 = 0 THEN 50 + n % 7 ELSE n % 600 END", 4000, "CASE WHEN n % 4 = 0 THEN 400 + n % 5 ELSE 300 + (n * 11) % 700 END", 2500)
            + Pair("Dn", "n % 150", 3000, "(n % 90) * 2", 1200)
            + Pair("Sm", "n % 40", 3000, "n % 25 + 10", 1200)
            + Pair("Hh", "CASE WHEN n % 5 < 2 THEN 150 ELSE n % 400 + 1 END", 5000, "CASE WHEN n % 20 < 9 THEN 220 ELSE (n * 3) % 300 + 101 END", 3000)
            + Pair("Wd", "(n * 13) % 5000", 6000, "(n * 17) % 4000 + 500", 2000)
            + Shaped + "\n"
            + FilteredShape;
    }

    private const string FilteredShape = """
        CREATE TABLE dbo.FlA (K INT NOT NULL, Z INT NOT NULL);
        CREATE TABLE dbo.FlB (K INT NOT NULL, Z INT NOT NULL);
        CREATE TABLE dbo.FlU (K INT NOT NULL PRIMARY KEY, Z INT NOT NULL, Y INT NULL);
        CREATE TABLE dbo.FlV (K INT NOT NULL PRIMARY KEY, Z INT NOT NULL);
        GO
        INSERT dbo.FlV SELECT TOP (250) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) * 2, ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 20 FROM sys.all_objects;
        INSERT dbo.FlU SELECT TOP (250) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) * 2, ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 20, CASE WHEN ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 7 = 0 THEN NULL ELSE ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) % 9 END FROM sys.all_objects;
        UPDATE STATISTICS dbo.FlU WITH FULLSCAN;
        CREATE STATISTICS ST_FlUZ ON dbo.FlU (Z) WITH FULLSCAN;
        CREATE STATISTICS ST_FlUY ON dbo.FlU (Y) WITH FULLSCAN;
        WITH N AS (SELECT TOP (5000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.FlA SELECT n % 400, n % 50 FROM N;
        WITH N AS (SELECT TOP (2500) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.FlB SELECT (n * 7) % 500, n % 30 FROM N;
        GO
        CREATE STATISTICS ST_FlAK ON dbo.FlA (K) WITH FULLSCAN;
        CREATE STATISTICS ST_FlAZ ON dbo.FlA (Z) WITH FULLSCAN;
        CREATE STATISTICS ST_FlBK ON dbo.FlB (K) WITH FULLSCAN;
        CREATE STATISTICS ST_FlBZ ON dbo.FlB (Z) WITH FULLSCAN;
        GO

        """;

    public static TheoryData<string, string, bool> FilteredQueries()
    {
        var data = new TheoryData<string, string, bool>();
        foreach (var hint in new[] { false, true })
        {
            var tag = hint ? "hint" : "plain";
            data.Add($"inner {tag}", "SELECT 1 AS c FROM dbo.FlA a INNER JOIN dbo.FlB b ON a.K = b.K WHERE a.Z < 10 AND b.Z < 5", hint);
            data.Add($"inner left only {tag}", "SELECT 1 AS c FROM dbo.FlA a INNER JOIN dbo.FlB b ON a.K = b.K WHERE a.Z < 10", hint);
            data.Add($"inner right only {tag}", "SELECT 1 AS c FROM dbo.FlA a INNER JOIN dbo.FlB b ON a.K = b.K WHERE b.Z < 5", hint);
            data.Add($"semi {tag}", "SELECT 1 AS c FROM dbo.FlA a WHERE a.Z < 10 AND EXISTS (SELECT 1 FROM dbo.FlB b WHERE b.Z < 5 AND a.K = b.K)", hint);
            data.Add($"semi left only {tag}", "SELECT 1 AS c FROM dbo.FlA a WHERE a.Z < 10 AND EXISTS (SELECT 1 FROM dbo.FlB b WHERE a.K = b.K)", hint);
            data.Add($"semi right only {tag}", "SELECT 1 AS c FROM dbo.FlA a WHERE EXISTS (SELECT 1 FROM dbo.FlB b WHERE b.Z < 5 AND a.K = b.K)", hint);
            data.Add($"anti {tag}", "SELECT 1 AS c FROM dbo.FlA a WHERE a.Z < 10 AND NOT EXISTS (SELECT 1 FROM dbo.FlB b WHERE b.Z < 5 AND a.K = b.K)", hint);
            data.Add($"anti left only {tag}", "SELECT 1 AS c FROM dbo.FlA a WHERE a.Z < 10 AND NOT EXISTS (SELECT 1 FROM dbo.FlB b WHERE a.K = b.K)", hint);
            data.Add($"anti right only {tag}", "SELECT 1 AS c FROM dbo.FlA a WHERE NOT EXISTS (SELECT 1 FROM dbo.FlB b WHERE b.Z < 5 AND a.K = b.K)", hint);
            data.Add($"semiR {tag}", "SELECT 1 AS c FROM dbo.FlB b WHERE b.Z < 5 AND EXISTS (SELECT 1 FROM dbo.FlA a WHERE a.Z < 10 AND a.K = b.K)", hint);
            data.Add($"antiR {tag}", "SELECT 1 AS c FROM dbo.FlB b WHERE b.Z < 5 AND NOT EXISTS (SELECT 1 FROM dbo.FlA a WHERE a.Z < 10 AND a.K = b.K)", hint);
            data.Add($"left outer {tag}", "SELECT 1 AS c FROM dbo.FlA a LEFT JOIN dbo.FlB b ON a.K = b.K AND b.Z < 5 WHERE a.Z < 10", hint);
            data.Add($"left outer left only {tag}", "SELECT 1 AS c FROM dbo.FlA a LEFT JOIN dbo.FlB b ON a.K = b.K WHERE a.Z < 10", hint);
            data.Add($"inner keyed {tag}", "SELECT 1 AS c FROM dbo.FlU u INNER JOIN dbo.FlA a ON u.K = a.K WHERE u.Z < 5 AND a.Z < 10", hint);
            data.Add($"semi keyed {tag}", "SELECT 1 AS c FROM dbo.FlU u WHERE u.Z < 5 AND EXISTS (SELECT 1 FROM dbo.FlA a WHERE a.Z < 10 AND a.K = u.K)", hint);
            data.Add($"anti keyed {tag}", "SELECT 1 AS c FROM dbo.FlU u WHERE u.Z < 5 AND NOT EXISTS (SELECT 1 FROM dbo.FlA a WHERE a.Z < 10 AND a.K = u.K)", hint);
            data.Add($"left outer keyed other side {tag}", "SELECT u.Z AS c FROM dbo.FlA a LEFT JOIN dbo.FlU u ON a.K = u.K AND u.Z < 5 WHERE a.Z < 10", hint);
            data.Add($"left outer keyed other side unfiltered {tag}", "SELECT u.Z AS c FROM dbo.FlA a LEFT JOIN dbo.FlU u ON a.K = u.K WHERE a.Z < 10", hint);
            data.Add($"left outer keyed preserved side {tag}", "SELECT 1 AS c FROM dbo.FlU u LEFT JOIN dbo.FlA a ON u.K = a.K AND a.Z < 10 WHERE u.Z < 5", hint);
            data.Add($"right outer keyed other side {tag}", "SELECT u.Z AS c FROM dbo.FlU u RIGHT JOIN dbo.FlA a ON a.K = u.K AND u.Z < 5 WHERE a.Z < 10", hint);
            data.Add($"right outer {tag}", "SELECT 1 AS c FROM dbo.FlA a RIGHT JOIN dbo.FlB b ON a.K = b.K AND a.Z < 10 WHERE b.Z < 5", hint);
        }

        return data;
    }

    [Theory]
    [InlineData(120, "SELECT u.Z AS c FROM dbo.FlA a LEFT JOIN dbo.FlU u ON a.K = u.K WHERE a.Z < 10")]
    [InlineData(120, "SELECT u.Z AS c FROM dbo.FlA a LEFT JOIN dbo.FlU u ON a.K = u.K AND u.Z < 5 WHERE a.Z < 10")]
    [InlineData(130, "SELECT u.Z AS c FROM dbo.FlA a LEFT JOIN dbo.FlU u ON a.K = u.K WHERE a.Z < 10")]
    [InlineData(130, "SELECT u.Z AS c FROM dbo.FlA a LEFT JOIN dbo.FlU u ON a.K = u.K AND u.Z < 5 WHERE a.Z < 10")]
    [InlineData(150, "SELECT u.Z AS c FROM dbo.FlA a LEFT JOIN dbo.FlU u ON a.K = u.K WHERE a.Z < 10")]
    [InlineData(150, "SELECT u.Z AS c FROM dbo.FlA a LEFT JOIN dbo.FlU u ON a.K = u.K AND u.Z < 5 WHERE a.Z < 10")]
    [InlineData(160, "SELECT u.Z AS c FROM dbo.FlA a LEFT JOIN dbo.FlU u ON a.K = u.K WHERE a.Z < 10")]
    [InlineData(160, "SELECT u.Z AS c FROM dbo.FlA a LEFT JOIN dbo.FlU u ON a.K = u.K AND u.Z < 5 WHERE a.Z < 10")]
    [InlineData(130, "SELECT u.Z AS c FROM dbo.FlU u RIGHT JOIN dbo.FlA a ON a.K = u.K WHERE a.Z < 10")]
    [InlineData(130, "SELECT u.Z AS c FROM dbo.FlA a FULL JOIN dbo.FlU u ON a.K = u.K")]
    [InlineData(170, "SELECT u.Z AS c FROM dbo.FlA a LEFT JOIN dbo.FlU u ON a.K = u.K AND u.Z < 5 WHERE a.Z < 10")]
    [InlineData(170, "SELECT u.Z AS c FROM dbo.FlA a LEFT JOIN dbo.FlU u ON a.K = u.K WHERE a.Z < 10")]
    [InlineData(170, "SELECT u.Z AS c FROM dbo.FlU u RIGHT JOIN dbo.FlA a ON a.K = u.K WHERE a.Z < 10")]
    [InlineData(170, "SELECT u.Z AS c FROM dbo.FlA a FULL JOIN dbo.FlU u ON a.K = u.K")]
    [InlineData(170, "SELECT a.Z AS c FROM dbo.FlU u LEFT JOIN dbo.FlA a ON a.K = u.K")]
    [InlineData(170, "SELECT a.Z AS c FROM dbo.FlU u RIGHT JOIN dbo.FlA a ON a.K = u.K WHERE a.Z < 10")]
    [InlineData(170, "SELECT v.Z AS c FROM dbo.FlV v FULL JOIN dbo.FlU u ON v.K = u.K")]
    [InlineData(170, "SELECT v.Z AS c FROM dbo.FlV v LEFT JOIN dbo.FlU u ON v.K = u.K AND u.Z < 5")]
    public async Task OuterKeyedOtherSideEstimateMatchesServer(int level, string sql)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var hint = $"OPTION (RECOMPILE, USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_{level}'));";
        var server = await JoinEstimateParityOracleTests.ServerRowsAsync(connStr, $"{sql} {hint}");
        var ours = JoinEstimateParityOracleTests.OurJoinRows(sql, catalog, CardinalityModelOptions.New(level));
        Assert.InRange(ours, server * (1.0 - ShowplanRelativePrecision) - 1e-6, server * (1.0 + ShowplanRelativePrecision) + 1e-6);
    }

    [Theory]
    [InlineData(150, "SELECT u.Z AS c FROM dbo.FlA a FULL JOIN dbo.FlU u ON a.K = u.K WHERE a.Z < 10 OR a.Z IS NULL", 1051.0)]
    [InlineData(170, "SELECT u.Z AS c FROM dbo.FlA a FULL JOIN dbo.FlU u ON a.K = u.K WHERE a.Z < 10 OR a.Z IS NULL", 1051.0)]
    public async Task NullTestOnOuterJoinNullExtendedColumnIsDeclined(int level, string sql, double recordedServerRows)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var hint = $"OPTION (RECOMPILE, USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_{level}'));";
        var server = await JoinEstimateParityOracleTests.ServerRowsAsync(connStr, $"{sql} {hint}");
        Assert.InRange(server, recordedServerRows * 0.99, recordedServerRows * 1.01);
        var declined = Assert.Throws<InvalidOperationException>(() => JoinEstimateParityOracleTests.OurJoinRows(sql, catalog, CardinalityModelOptions.New(level)));
        Assert.Contains("not modelled", declined.Message);
        if (level >= 170)
        {
            Assert.Contains("null-extends", declined.Message);
        }
    }

    [Theory]
    [InlineData("SELECT 1 AS c FROM dbo.FlA a LEFT JOIN dbo.FlU u ON a.K = u.K WHERE u.Y IS NOT NULL")]
    [InlineData("SELECT 1 AS c FROM dbo.FlA a LEFT JOIN dbo.FlU u ON a.K = u.K WHERE u.Z IS NOT NULL")]
    [InlineData("SELECT 1 AS c FROM dbo.FlU u LEFT JOIN dbo.FlA a ON a.K = u.K WHERE u.Y IS NULL")]
    [InlineData("SELECT 1 AS c FROM dbo.NaA a LEFT JOIN dbo.NaB b ON a.K = b.K WHERE b.K IS NULL")]
    [InlineData("SELECT 1 AS c FROM dbo.NaB a LEFT JOIN dbo.NaA b ON a.K = b.K WHERE b.K IS NULL")]
    [InlineData("SELECT 1 AS c FROM dbo.SpA a LEFT JOIN dbo.SpB b ON a.K = b.K WHERE b.K IS NULL")]
    [InlineData("SELECT 1 AS c FROM dbo.SkA a LEFT JOIN dbo.SkB b ON a.K = b.K WHERE b.K IS NULL AND a.K > 100")]
    [InlineData("SELECT 1 AS c FROM dbo.DnB a LEFT JOIN dbo.DnA b ON a.K = b.K WHERE b.K IS NULL")]
    [InlineData("SELECT 1 AS c FROM dbo.SmA b RIGHT JOIN dbo.SmB a ON a.K = b.K WHERE b.K IS NULL")]
    [InlineData("SELECT 1 AS c FROM dbo.NullA a LEFT JOIN dbo.NullB b ON a.K = b.K WHERE b.K IS NULL")]
    [InlineData("SELECT 1 AS c FROM dbo.NullB a LEFT JOIN dbo.NullA b ON a.K = b.K WHERE b.K IS NULL AND a.K > 50")]
    [InlineData("SELECT 1 AS c FROM dbo.GrowA a LEFT JOIN dbo.GrowB b ON a.K = b.K WHERE b.K IS NULL")]
    [InlineData("SELECT 1 AS c FROM dbo.FlA a LEFT JOIN dbo.FlU u ON a.K = u.K WHERE u.K IS NULL")]
    [InlineData("SELECT 1 AS c FROM dbo.FlA a LEFT JOIN dbo.FlU u ON a.K = u.K WHERE u.K IS NULL AND a.Z < 10")]
    [InlineData("SELECT 1 AS c FROM dbo.FlA a LEFT JOIN dbo.FlU u ON a.K = u.K WHERE u.K IS NULL AND a.Z < 10 AND a.K > 100")]
    [InlineData("SELECT 1 AS c FROM dbo.FlA a LEFT JOIN dbo.FlU u ON a.K = u.K AND u.Z < 5 WHERE u.K IS NULL")]
    [InlineData("SELECT 1 AS c FROM dbo.FlA a LEFT JOIN dbo.FlU u ON a.K = u.K WHERE u.K IS NULL AND u.Z < 3")]
    [InlineData("SELECT 1 AS c FROM dbo.FlU u RIGHT JOIN dbo.FlA a ON a.K = u.K WHERE u.K IS NULL")]
    [InlineData("SELECT 1 AS c FROM dbo.FlA a LEFT JOIN dbo.FlU u ON a.K = u.K WHERE u.Y = 3")]
    public async Task NullFilterOverOuterJoinMatchesServer(string sql)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var server = await JoinEstimateParityOracleTests.ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE, USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_170'));");
        var ours = JoinEstimateParityOracleTests.OurJoinRows(sql, catalog, CardinalityModelOptions.New(170));
        Assert.InRange(ours, server * (1.0 - ShowplanRelativePrecision) - 1e-6, server * (1.0 + ShowplanRelativePrecision) + 1e-6);
    }

    [Theory]
    [InlineData("SELECT 1 AS c FROM dbo.FlA a LEFT JOIN dbo.FlU u ON a.K = u.K WHERE u.Y IS NULL")]
    [InlineData("SELECT 1 AS c FROM dbo.FlA a LEFT JOIN dbo.FlU u ON a.K = u.K WHERE u.Y IS NULL AND a.Z < 10")]
    [InlineData("SELECT 1 AS c FROM dbo.FlU u RIGHT JOIN dbo.FlA a ON a.K = u.K WHERE u.Y IS NULL")]
    [InlineData("SELECT 1 AS c FROM dbo.FlA a LEFT JOIN dbo.FlU u ON a.K = u.K WHERE u.K IS NULL OR a.Z < 3")]
    [InlineData("SELECT 1 AS c FROM dbo.FlA a LEFT JOIN dbo.FlU u ON a.K = u.K WHERE u.Y IS NULL OR u.Z < 5")]
    [InlineData("SELECT 1 AS c FROM dbo.FlA a FULL JOIN dbo.FlU u ON a.K = u.K WHERE u.K IS NULL")]
    [InlineData("SELECT 1 AS c FROM dbo.FlA a FULL JOIN dbo.FlU u ON a.K = u.K WHERE a.K IS NULL")]
    public async Task NullTestOnNullExtendedColumnBeyondTheModelledShapesIsDeclined(string sql)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var server = await JoinEstimateParityOracleTests.ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE, USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_170'));");
        Assert.True(server > 0.0);
        var declined = Assert.Throws<InvalidOperationException>(() => JoinEstimateParityOracleTests.OurJoinRows(sql, catalog, CardinalityModelOptions.New(170)));
        Assert.Contains("not modelled", declined.Message);
    }

    [Theory]
    [InlineData(160, "SELECT 1 AS c FROM dbo.FlA a LEFT JOIN dbo.FlU u ON a.K = u.K WHERE u.Z IS NULL")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.FlA a LEFT JOIN dbo.FlU u ON a.K = u.K WHERE u.Z IS NULL")]
    [InlineData(160, "SELECT 1 AS c FROM dbo.FlA a LEFT JOIN dbo.FlU u ON a.K = u.K AND u.Z < 5 WHERE u.Z IS NULL")]
    [InlineData(170, "SELECT 1 AS c FROM dbo.FlA a LEFT JOIN dbo.FlU u ON a.K = u.K AND u.Z < 5 WHERE u.Z IS NULL")]
    [InlineData(160, "SELECT 1 AS c FROM dbo.FlU u RIGHT JOIN dbo.FlA a ON a.K = u.K WHERE u.Z IS NULL")]
    public async Task NullFilterOnNonJoinColumnMatchesServerAtTheDatabaseLevel(int level, string sql)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        catalog.CompatibilityLevel = level;
        var server = await JoinEstimateParityOracleTests.ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE, USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_{level}'));");
        var ours = JoinEstimateParityOracleTests.OurJoinRows(sql, catalog, CardinalityModelOptions.New(level));
        Assert.InRange(ours, server * (1.0 - ShowplanRelativePrecision) - 1e-6, server * (1.0 + ShowplanRelativePrecision) + 1e-6);
    }

    public static TheoryData<string, string, bool> FilteredPendingQueries()
    {
        var data = new TheoryData<string, string, bool>();
        data.Add("inner key statistics not yet built", "SELECT 1 AS c FROM dbo.FlA a INNER JOIN dbo.FlV v ON a.K = v.K WHERE a.Z < 10", false);
        return data;
    }

    public static TheoryData<string, string, bool> OneSidedOuterQueries()
    {
        var data = new TheoryData<string, string, bool>();
        foreach (var hint in new[] { false, true })
        {
            var tag = hint ? "hint" : "plain";
            data.Add($"full outer both sides {tag}", "SELECT 1 AS c FROM dbo.FlA a FULL JOIN dbo.FlB b ON a.K = b.K AND a.Z < 10 AND b.Z < 5", hint);
            data.Add($"full outer left side {tag}", "SELECT 1 AS c FROM dbo.FlA a FULL JOIN dbo.FlB b ON a.K = b.K AND a.Z < 10", hint);
            data.Add($"full outer right side {tag}", "SELECT 1 AS c FROM dbo.FlA a FULL JOIN dbo.FlB b ON a.K = b.K AND b.Z < 5", hint);
            data.Add($"left outer preserved side {tag}", "SELECT 1 AS c FROM dbo.FlA a LEFT JOIN dbo.FlB b ON a.K = b.K AND a.Z < 10", hint);
            data.Add($"left outer both sides {tag}", "SELECT 1 AS c FROM dbo.FlA a LEFT JOIN dbo.FlB b ON a.K = b.K AND a.Z < 10 AND b.Z < 5", hint);
            data.Add($"right outer preserved side {tag}", "SELECT 1 AS c FROM dbo.FlA a RIGHT JOIN dbo.FlB b ON a.K = b.K AND b.Z < 5", hint);
            data.Add($"right outer both sides {tag}", "SELECT 1 AS c FROM dbo.FlA a RIGHT JOIN dbo.FlB b ON a.K = b.K AND a.Z < 10 AND b.Z < 5", hint);
        }

        return data;
    }

    [Theory(Skip = "Statistics the engine builds at compile time on first use are absent from the catalog snapshot the tool reads")]
    [MemberData(nameof(FilteredPendingQueries))]
    public async Task FilteredOuterPendingEstimateMatchesServer(string name, string sql, bool assumeJoinPredicateDependsOnFilters)
    {
        await FilteredEstimateMatchesServer(name, sql, assumeJoinPredicateDependsOnFilters);
    }

    [Theory]
    [MemberData(nameof(OneSidedOuterQueries))]
    public async Task OneSidedOuterEstimateMatchesServer(string name, string sql, bool assumeJoinPredicateDependsOnFilters)
    {
        await FilteredEstimateMatchesServer(name, sql, assumeJoinPredicateDependsOnFilters);
    }

    public static TheoryData<string, string, bool> MultiEdgeQueries()
    {
        var data = new TheoryData<string, string, bool>();
        foreach (var hint in new[] { false, true })
        {
            var tag = hint ? "hint" : "plain";
            data.Add($"inner two equalities {tag}", "SELECT 1 AS c FROM dbo.FlA a INNER JOIN dbo.FlB b ON a.K = b.K AND a.Z = b.Z", hint);
            data.Add($"semi two equalities {tag}", "SELECT 1 AS c FROM dbo.FlA a WHERE EXISTS (SELECT 1 FROM dbo.FlB b WHERE a.K = b.K AND a.Z = b.Z)", hint);
            data.Add($"anti two equalities {tag}", "SELECT 1 AS c FROM dbo.FlA a WHERE NOT EXISTS (SELECT 1 FROM dbo.FlB b WHERE a.K = b.K AND a.Z = b.Z)", hint);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(MultiEdgeQueries))]
    public async Task MultiEdgeEstimateMatchesServer(string name, string sql, bool assumeJoinPredicateDependsOnFilters)
    {
        await FilteredEstimateMatchesServer(name, sql, assumeJoinPredicateDependsOnFilters);
    }


    [Theory]
    [MemberData(nameof(FilteredQueries))]
    public async Task FilteredEstimateMatchesServer(string name, string sql, bool assumeJoinPredicateDependsOnFilters)
    {
        Assert.NotEmpty(name);
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var hint = assumeJoinPredicateDependsOnFilters ? ", USE HINT('ASSUME_JOIN_PREDICATE_DEPENDS_ON_FILTERS')" : string.Empty;
        var server = await JoinEstimateParityOracleTests.ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE{hint});");
        var model = CardinalityModelOptions.New(170) with { AssumeJoinPredicateDependsOnFilters = assumeJoinPredicateDependsOnFilters };
        var ours = JoinEstimateParityOracleTests.OurJoinRows(sql, catalog, model);
        Assert.InRange(ours, server * (1.0 - ShowplanRelativePrecision) - 1e-6, server * (1.0 + ShowplanRelativePrecision) + 1e-6);
    }

    private const string Shaped = """
        CREATE TABLE dbo.GrowA (K INT NOT NULL, J INT NOT NULL);
        CREATE TABLE dbo.GrowB (K INT NOT NULL, J INT NOT NULL);
        CREATE TABLE dbo.OvA (K INT NOT NULL);
        CREATE TABLE dbo.OvB (K INT NOT NULL);
        CREATE TABLE dbo.NullA (K INT NULL);
        CREATE TABLE dbo.NullB (K INT NULL);
        CREATE TABLE dbo.Nul2A (K INT NULL);
        CREATE TABLE dbo.Nul2B (K INT NULL);
        CREATE TABLE dbo.ConA (K INT NOT NULL);
        CREATE TABLE dbo.ConB (K INT NOT NULL);
        CREATE TABLE dbo.Con2 (K INT NOT NULL);
        CREATE TABLE dbo.Con3 (K INT NULL);
        GO
        WITH N AS (SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.ConA SELECT 7 FROM N;
        WITH N AS (SELECT TOP (500) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.ConB SELECT 7 FROM N;
        WITH N AS (SELECT TOP (400) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.Con2 SELECT 9 FROM N;
        WITH N AS (SELECT TOP (300) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.Con3 SELECT CASE WHEN n % 3 = 0 THEN NULL ELSE 7 END FROM N;
        GO
        WITH N AS (SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.GrowA SELECT n % 100 + 1, n % 10 FROM N;
        WITH N AS (SELECT TOP (500) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.GrowB SELECT n % 150 + 1, n % 5 FROM N;
        WITH N AS (SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.OvA SELECT n % 100 + 1 FROM N;
        WITH N AS (SELECT TOP (500) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.OvB SELECT n % 150 + 1 FROM N;
        WITH N AS (SELECT TOP (3000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.NullA SELECT CASE WHEN n % 5 = 0 THEN NULL ELSE n % 300 END FROM N;
        WITH N AS (SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.NullB SELECT CASE WHEN n % 10 = 0 THEN NULL ELSE n % 200 END FROM N;
        WITH N AS (SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.Nul2A SELECT CASE WHEN n % 4 = 0 THEN NULL ELSE n % 50 END FROM N;
        WITH N AS (SELECT TOP (800) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.Nul2B SELECT CASE WHEN n % 3 = 0 THEN NULL ELSE n % 40 END FROM N;
        GO
        CREATE STATISTICS ST_GrowA ON dbo.GrowA (K) WITH FULLSCAN;
        CREATE STATISTICS ST_GrowB ON dbo.GrowB (K) WITH FULLSCAN;
        CREATE STATISTICS ST_OvA ON dbo.OvA (K) WITH FULLSCAN;
        CREATE STATISTICS ST_OvB ON dbo.OvB (K) WITH FULLSCAN;
        CREATE STATISTICS ST_NullA ON dbo.NullA (K) WITH FULLSCAN;
        CREATE STATISTICS ST_NullB ON dbo.NullB (K) WITH FULLSCAN;
        CREATE STATISTICS ST_Nul2A ON dbo.Nul2A (K) WITH FULLSCAN;
        CREATE STATISTICS ST_Nul2B ON dbo.Nul2B (K) WITH FULLSCAN;
        CREATE STATISTICS ST_ConA ON dbo.ConA (K) WITH FULLSCAN;
        CREATE STATISTICS ST_ConB ON dbo.ConB (K) WITH FULLSCAN;
        CREATE STATISTICS ST_Con2 ON dbo.Con2 (K) WITH FULLSCAN;
        CREATE STATISTICS ST_Con3 ON dbo.Con3 (K) WITH FULLSCAN;
        GO
        WITH N AS (SELECT TOP (300) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.GrowA SELECT 40 + n % 30, n % 10 FROM N;
        WITH N AS (SELECT TOP (200) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.GrowB SELECT 60 + n % 50, n % 5 FROM N;
        WITH N AS (SELECT TOP (300) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.OvA SELECT 1000 + n FROM N;
        GO
        """;
    public static TheoryData<string, string> Queries()
    {
        var data = new TheoryData<string, string>();
        foreach (var s in new[] { "Na", "Sp", "Sk", "Dn", "Sm", "Hh", "Wd" })
        {
            data.Add($"{s} inner", $"SELECT 1 AS c FROM dbo.{s}A a INNER JOIN dbo.{s}B b ON a.K = b.K");
            data.Add($"{s} semi", $"SELECT 1 AS c FROM dbo.{s}A a WHERE EXISTS (SELECT 1 FROM dbo.{s}B b WHERE a.K = b.K)");
            data.Add($"{s} anti", $"SELECT 1 AS c FROM dbo.{s}A a WHERE NOT EXISTS (SELECT 1 FROM dbo.{s}B b WHERE a.K = b.K)");
            data.Add($"{s} semiR", $"SELECT 1 AS c FROM dbo.{s}B b WHERE EXISTS (SELECT 1 FROM dbo.{s}A a WHERE a.K = b.K)");
            data.Add($"{s} antiR", $"SELECT 1 AS c FROM dbo.{s}B b WHERE NOT EXISTS (SELECT 1 FROM dbo.{s}A a WHERE a.K = b.K)");
        }

        foreach (var s in new[] { "Grow", "Ov" })
        {
            data.Add($"{s} inner", $"SELECT 1 AS c FROM dbo.{s}A a INNER JOIN dbo.{s}B b ON a.K = b.K");
            data.Add($"{s} semi", $"SELECT 1 AS c FROM dbo.{s}A a WHERE EXISTS (SELECT 1 FROM dbo.{s}B b WHERE a.K = b.K)");
            data.Add($"{s} anti", $"SELECT 1 AS c FROM dbo.{s}A a WHERE NOT EXISTS (SELECT 1 FROM dbo.{s}B b WHERE a.K = b.K)");
            data.Add($"{s} lt", $"SELECT 1 AS c FROM dbo.{s}A a INNER JOIN dbo.{s}B b ON a.K < b.K");
        }

        foreach (var s in new[] { "Null", "Nul2" })
        {
            data.Add($"{s} nse-inner", $"SELECT 1 AS c FROM dbo.{s}A a INNER JOIN dbo.{s}B b ON a.K IS NOT DISTINCT FROM b.K");
            data.Add($"{s} nse-semi", $"SELECT 1 AS c FROM dbo.{s}A a WHERE EXISTS (SELECT 1 FROM dbo.{s}B b WHERE a.K IS NOT DISTINCT FROM b.K)");
            data.Add($"{s} nse-anti", $"SELECT 1 AS c FROM dbo.{s}A a WHERE NOT EXISTS (SELECT 1 FROM dbo.{s}B b WHERE a.K IS NOT DISTINCT FROM b.K)");
            data.Add($"{s} eq-anti", $"SELECT 1 AS c FROM dbo.{s}A a WHERE NOT EXISTS (SELECT 1 FROM dbo.{s}B b WHERE a.K = b.K)");
        }

        foreach (var (l, r) in new[] { ("ConA", "ConB"), ("ConA", "NullB"), ("Con3", "Con3"), ("Con3", "NullB"), ("NullA", "Con3") })
        {
            foreach (var op in new[] { "=", "<", ">=", "<>" })
            {
                data.Add($"{l}-{r} inner {op}", $"SELECT 1 AS c FROM dbo.{l} a INNER JOIN dbo.{r} b ON a.K {op} b.K");
                data.Add($"{l}-{r} semi {op}", $"SELECT 1 AS c FROM dbo.{l} a WHERE EXISTS (SELECT 1 FROM dbo.{r} b WHERE a.K {op} b.K)");
                data.Add($"{l}-{r} anti {op}", $"SELECT 1 AS c FROM dbo.{l} a WHERE NOT EXISTS (SELECT 1 FROM dbo.{r} b WHERE a.K {op} b.K)");
            }

            data.Add($"{l}-{r} nse-inner", $"SELECT 1 AS c FROM dbo.{l} a INNER JOIN dbo.{r} b ON a.K IS NOT DISTINCT FROM b.K");
        }

        data.Add("ConA-Con2 inner =", "SELECT 1 AS c FROM dbo.ConA a INNER JOIN dbo.Con2 b ON a.K = b.K");
        data.Add("ConA-Con2 semi =", "SELECT 1 AS c FROM dbo.ConA a WHERE EXISTS (SELECT 1 FROM dbo.Con2 b WHERE a.K = b.K)");
        data.Add("ConA-Con2 anti =", "SELECT 1 AS c FROM dbo.ConA a WHERE NOT EXISTS (SELECT 1 FROM dbo.Con2 b WHERE a.K = b.K)");
        data.Add("ConA-Con2 inner <>", "SELECT 1 AS c FROM dbo.ConA a INNER JOIN dbo.Con2 b ON a.K <> b.K");
        return data;
    }

    public static TheoryData<string, string> DisjointSingleValueQueries() => new()
    {
        { "ConA-Con2 inner <", "SELECT 1 AS c FROM dbo.ConA a INNER JOIN dbo.Con2 b ON a.K < b.K" },
        { "ConA-Con2 semi <", "SELECT 1 AS c FROM dbo.ConA a WHERE EXISTS (SELECT 1 FROM dbo.Con2 b WHERE a.K < b.K)" },
        { "ConA-Con2 anti >=", "SELECT 1 AS c FROM dbo.ConA a WHERE NOT EXISTS (SELECT 1 FROM dbo.Con2 b WHERE a.K >= b.K)" },
    };

    [Theory]
    [MemberData(nameof(Queries))]
    public async Task EstimateMatchesServer(string name, string sql)
    {
        Assert.NotEmpty(name);
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var server = await JoinEstimateParityOracleTests.ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE);");
        var ours = JoinEstimateParityOracleTests.OurJoinRows(sql, catalog, CardinalityModelOptions.New(170));
        Assert.InRange(ours, server * (1.0 - ShowplanRelativePrecision) - 1e-6, server * (1.0 + ShowplanRelativePrecision) + 1e-6);
    }

    [Theory]
    [MemberData(nameof(DisjointSingleValueQueries))]
    public async Task DisjointSingleValueEstimateMatchesServer(string name, string sql) => await EstimateMatchesServer(name, sql);
}
