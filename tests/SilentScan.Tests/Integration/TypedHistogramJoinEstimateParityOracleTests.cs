using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

public abstract class TypedHistogramJoinEstimateParityOracleBase : IAsyncLifetime
{
    private readonly string _databaseName = $"TypedJoinEstimate_{Guid.NewGuid():N}";

    private const double ShowplanRelativePrecision = 2e-5;

    protected abstract SqlServerOptions Options { get; }

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);
        await new ScriptDeployer(Options).DeployAsync(Script, _databaseName);
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    private const string Script = """
        ALTER DATABASE CURRENT SET AUTO_UPDATE_STATISTICS OFF;
        ALTER DATABASE CURRENT SET AUTO_CREATE_STATISTICS OFF;
        GO
        CREATE TABLE dbo.TypA (D DATE NOT NULL, V VARCHAR(20) NOT NULL, M DECIMAL(10,2) NOT NULL, S INT NULL, W DATETIME2(3) NOT NULL, P DECIMAL(9,0) NOT NULL);
        CREATE TABLE dbo.TypB (D DATE NOT NULL, V VARCHAR(20) NOT NULL, M DECIMAL(10,2) NOT NULL, S INT NULL, W DATETIME2(3) NOT NULL, P DECIMAL(9,0) NOT NULL);
        GO
        WITH N AS (SELECT TOP (3000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.TypA SELECT DATEADD(DAY, n % 300, '2020-01-01'), CONCAT('k', RIGHT(CONCAT('0000', n % 300), 4)), (n % 300) * 1.25,
            CASE WHEN n % 11 = 0 THEN NULL WHEN n % 3 = 0 THEN 7 ELSE n % 300 END, DATEADD(HOUR, n % 300, '2020-01-01'), n % 300 FROM N;
        WITH N AS (SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
        INSERT dbo.TypB SELECT DATEADD(DAY, n % 200, '2020-01-01'), CONCAT('k', RIGHT(CONCAT('0000', n % 200), 4)), (n % 200) * 1.25,
            CASE WHEN n % 7 = 0 THEN NULL WHEN n % 4 = 0 THEN 150 ELSE n % 200 END, DATEADD(HOUR, n % 200, '2020-01-01'), n % 200 FROM N;
        CREATE STATISTICS ST_TypAD ON dbo.TypA (D) WITH FULLSCAN;
        CREATE STATISTICS ST_TypBD ON dbo.TypB (D) WITH FULLSCAN;
        CREATE STATISTICS ST_TypAV ON dbo.TypA (V) WITH FULLSCAN;
        CREATE STATISTICS ST_TypBV ON dbo.TypB (V) WITH FULLSCAN;
        CREATE STATISTICS ST_TypAM ON dbo.TypA (M) WITH FULLSCAN;
        CREATE STATISTICS ST_TypBM ON dbo.TypB (M) WITH FULLSCAN;
        CREATE STATISTICS ST_TypAS ON dbo.TypA (S) WITH FULLSCAN;
        CREATE STATISTICS ST_TypBS ON dbo.TypB (S) WITH FULLSCAN;
        CREATE STATISTICS ST_TypAW ON dbo.TypA (W) WITH FULLSCAN;
        CREATE STATISTICS ST_TypBW ON dbo.TypB (W) WITH FULLSCAN;
        CREATE STATISTICS ST_TypAP ON dbo.TypA (P) WITH FULLSCAN;
        CREATE STATISTICS ST_TypBP ON dbo.TypB (P) WITH FULLSCAN;
        GO
        """;

    protected async Task AssertMatchesServerAsync(int compatibilityLevel, string sql)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var server = await JoinEstimateParityOracleTests.ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE, USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_{compatibilityLevel}'));");
        var ours = JoinEstimateParityOracleTests.OurJoinRows(sql, catalog, CardinalityModelOptions.New(compatibilityLevel));
        Assert.InRange(ours, server * (1.0 - ShowplanRelativePrecision), server * (1.0 + ShowplanRelativePrecision));
    }
}

[Trait("Category", "Oracle")]
public sealed class TypedHistogramJoinEstimateParityOracleTests : TypedHistogramJoinEstimateParityOracleBase
{
    protected override SqlServerOptions Options { get; } = SqlServerOptions.LocalDockerLatest;

    [Theory]
    [InlineData(170, "D", "<")]
    [InlineData(170, "D", ">=")]
    [InlineData(170, "D", "<>")]
    [InlineData(170, "M", "<")]
    [InlineData(170, "M", ">")]
    [InlineData(170, "M", "<=")]
    [InlineData(170, "V", "<")]
    [InlineData(170, "V", ">=")]
    [InlineData(170, "S", "<")]
    [InlineData(170, "S", ">")]
    [InlineData(170, "S", "<>")]
    [InlineData(170, "W", "<")]
    [InlineData(170, "W", ">=")]
    [InlineData(170, "P", "<")]
    [InlineData(170, "P", ">")]
    [InlineData(170, "P", "<>")]
    [InlineData(130, "D", "<")]
    [InlineData(130, "S", ">")]
    public async Task InnerInequalityJoinEstimateMatchesServer(int compatibilityLevel, string column, string op) =>
        await AssertMatchesServerAsync(compatibilityLevel, $"SELECT 1 AS c FROM dbo.TypA a INNER JOIN dbo.TypB b ON a.{column} {op} b.{column}");

    [Theory]
    [InlineData(170, "D", "<")]
    [InlineData(170, "D", ">")]
    [InlineData(170, "D", "<>")]
    [InlineData(170, "M", "<=")]
    [InlineData(170, "M", ">=")]
    [InlineData(170, "V", "<")]
    [InlineData(170, "S", "<")]
    [InlineData(170, "S", ">=")]
    [InlineData(170, "S", "<>")]
    [InlineData(170, "W", ">")]
    [InlineData(170, "P", "<=")]
    public async Task SemiInequalityJoinEstimateMatchesServer(int compatibilityLevel, string column, string op) =>
        await AssertMatchesServerAsync(compatibilityLevel, $"SELECT 1 AS c FROM dbo.TypA a WHERE EXISTS (SELECT 1 FROM dbo.TypB b WHERE a.{column} {op} b.{column})");

    [Theory]
    [InlineData(170, "D", "<")]
    [InlineData(170, "D", ">=")]
    [InlineData(170, "D", "<>")]
    [InlineData(170, "M", ">")]
    [InlineData(170, "V", ">")]
    [InlineData(170, "S", "<")]
    [InlineData(170, "S", ">")]
    [InlineData(170, "S", "<>")]
    [InlineData(170, "W", "<=")]
    [InlineData(170, "P", ">=")]
    public async Task AntiInequalityJoinEstimateMatchesServer(int compatibilityLevel, string column, string op) =>
        await AssertMatchesServerAsync(compatibilityLevel, $"SELECT 1 AS c FROM dbo.TypA a WHERE NOT EXISTS (SELECT 1 FROM dbo.TypB b WHERE a.{column} {op} b.{column})");
}

[Trait("Category", "Oracle")]
public sealed class TypedHistogramJoinEstimateParityOracle2022Tests : TypedHistogramJoinEstimateParityOracleBase
{
    protected override SqlServerOptions Options { get; } = SqlServerOptions.LocalDocker;

    [Theory]
    [InlineData(160, "D", "<")]
    [InlineData(160, "S", ">")]
    [InlineData(150, "M", "<=")]
    [InlineData(140, "P", ">=")]
    [InlineData(130, "V", "<")]
    [InlineData(160, "S", "<>")]
    public async Task InnerInequalityJoinEstimateMatchesServer(int compatibilityLevel, string column, string op) =>
        await AssertMatchesServerAsync(compatibilityLevel, $"SELECT 1 AS c FROM dbo.TypA a INNER JOIN dbo.TypB b ON a.{column} {op} b.{column}");

    [Theory]
    [InlineData(160, "D", "<")]
    [InlineData(160, "S", ">=")]
    [InlineData(150, "M", ">")]
    public async Task SemiInequalityJoinEstimateMatchesServer(int compatibilityLevel, string column, string op) =>
        await AssertMatchesServerAsync(compatibilityLevel, $"SELECT 1 AS c FROM dbo.TypA a WHERE EXISTS (SELECT 1 FROM dbo.TypB b WHERE a.{column} {op} b.{column})");

    [Theory]
    [InlineData(160, "D", ">")]
    [InlineData(160, "S", "<")]
    [InlineData(150, "P", "<>")]
    public async Task AntiInequalityJoinEstimateMatchesServer(int compatibilityLevel, string column, string op) =>
        await AssertMatchesServerAsync(compatibilityLevel, $"SELECT 1 AS c FROM dbo.TypA a WHERE NOT EXISTS (SELECT 1 FROM dbo.TypB b WHERE a.{column} {op} b.{column})");
}
