using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class LikeStringSummaryOracleTests : IAsyncLifetime
{
    private const double RelativePrecision = 2e-5;

    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private readonly string _databaseName = $"{nameof(LikeStringSummaryOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);
        await new ScriptDeployer(Options).DeployAsync(
            """
            ALTER DATABASE CURRENT SET AUTO_UPDATE_STATISTICS OFF;
            ALTER DATABASE CURRENT SET AUTO_CREATE_STATISTICS OFF;
            GO
            CREATE TABLE dbo.T (
                I INT NOT NULL,
                Vi VARCHAR(12) COLLATE SQL_Latin1_General_CP1_CI_AS NULL,
                Vs VARCHAR(12) COLLATE SQL_Latin1_General_CP1_CS_AS NULL,
                Vw VARCHAR(12) COLLATE Latin1_General_CI_AS NULL,
                Vb VARCHAR(12) COLLATE Latin1_General_100_BIN2 NULL);
            GO
            WITH N AS (SELECT TOP (3000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT dbo.T
            SELECT (n * 7) % 997,
                   IIF(n % 7 = 0, NULL, v), IIF(n % 7 = 0, NULL, v), IIF(n % 7 = 0, NULL, v), IIF(n % 7 = 0, NULL, v)
            FROM N CROSS APPLY (SELECT CASE WHEN n % 11 = 0
                THEN CONCAT(CHAR(65 + n % 23), '_', RIGHT(CONCAT('00', n % 97), 2))
                ELSE CONCAT(IIF(n % 2 = 0, CHAR(65 + n % 23), CHAR(97 + n % 23)), CHAR(97 + (n / 26) % 26), RIGHT(CONCAT('00', n % 97), 2)) END) AS x(v);
            CREATE STATISTICS ST_I ON dbo.T (I) WITH FULLSCAN;
            CREATE STATISTICS ST_Vi ON dbo.T (Vi) WITH FULLSCAN;
            CREATE STATISTICS ST_Vs ON dbo.T (Vs) WITH FULLSCAN;
            CREATE STATISTICS ST_Vw ON dbo.T (Vw) WITH FULLSCAN;
            CREATE STATISTICS ST_Vb ON dbo.T (Vb) WITH FULLSCAN;
            GO
            """,
            _databaseName);
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    [Theory]
    [InlineData("t.Vi LIKE 'a%'", true)]
    [InlineData("t.Vi LIKE 'A%'", true)]
    [InlineData("t.Vi LIKE 'ab%'", true)]
    [InlineData("t.Vi LIKE 'zz%'", true)]
    [InlineData("t.Vi LIKE '%1%'", true)]
    [InlineData("t.Vi LIKE '%1'", true)]
    [InlineData("t.Vi LIKE 'a%1'", true)]
    [InlineData("t.Vi LIKE 'a_%'", true)]
    [InlineData("t.Vi LIKE '_a%'", true)]
    [InlineData("t.Vi LIKE '%a_1'", true)]
    [InlineData("t.Vi LIKE 'D_1%'", true)]
    [InlineData("t.Vi LIKE 'a%%1'", true)]
    [InlineData("t.Vi LIKE '%a%1%'", true)]
    [InlineData("t.Vi LIKE '__'", true)]
    [InlineData("t.Vi LIKE '_a__'", true)]
    [InlineData("t.Vi LIKE '[a-c]%'", false)]
    [InlineData("t.Vi LIKE '%[0-3]'", false)]
    [InlineData("t.Vi LIKE '[^a-c]%'", false)]
    [InlineData("t.Vi LIKE 'a[a-c]%'", false)]
    [InlineData("t.Vi NOT LIKE 'a%'", true)]
    [InlineData("t.Vi NOT LIKE '%1%'", true)]
    [InlineData("t.Vi NOT LIKE 'zz%'", true)]
    [InlineData("NOT (t.Vi LIKE 'a%')", true)]
    [InlineData("NOT (t.Vi NOT LIKE 'a%')", true)]
    [InlineData("t.Vs LIKE 'a%'", true)]
    [InlineData("t.Vs LIKE 'A%'", true)]
    [InlineData("t.Vs LIKE '%1%'", true)]
    [InlineData("t.Vs LIKE 'a_%'", true)]
    [InlineData("t.Vs NOT LIKE 'A%'", true)]
    [InlineData("t.Vi LIKE 'a%' AND t.I > 100", true)]
    [InlineData("t.Vi LIKE '%1%' AND t.I < 500", true)]
    [InlineData("t.Vi LIKE 'a%' OR t.I > 900", true)]
    [InlineData("t.Vi LIKE 'a%' AND t.Vi LIKE '%1'", true)]
    [InlineData("t.Vi LIKE 'a%' OR t.Vi LIKE '%1'", true)]
    [InlineData("t.Vi LIKE 'a%' AND t.Vi LIKE '%1%'", true)]
    [InlineData("t.Vi LIKE 'a%' OR t.Vi LIKE '%1%'", true)]
    [InlineData("t.Vi LIKE 'a%' AND t.Vi NOT LIKE '%1'", true)]
    [InlineData("t.Vi LIKE 'a%' OR t.Vi NOT LIKE '%1'", true)]
    [InlineData("t.Vi LIKE 'a%' OR t.Vi LIKE '%1' OR t.Vi LIKE '_b%'", true)]
    [InlineData("t.Vi LIKE '%a%' AND t.Vi LIKE '%1%' AND t.Vi NOT LIKE 'b%'", true)]
    [InlineData("t.Vi LIKE 'a%' AND t.Vi LIKE '%1' AND t.I > 100", true)]
    [InlineData("t.Vi LIKE 'a%' AND t.Vs LIKE '%1'", true)]
    [InlineData("t.Vi LIKE 'a%' AND t.Vi IS NOT NULL", true)]
    [InlineData("t.Vi > 'b' AND t.Vi < 'a'", true)]
    [InlineData("t.Vi LIKE 'a%' AND t.Vi IS NULL", true)]
    [InlineData("t.Vi LIKE 'a%' AND t.Vi < 'A'", true)]
    [InlineData("t.I > 5 AND t.I < 3", true)]
    [InlineData("t.I IS NULL AND t.I IS NOT NULL", true)]
    [InlineData("t.I = 1 AND t.I = 2", true)]
    [InlineData("1 = 0", true)]
    [InlineData("t.Vi = 'ab12'", true)]
    [InlineData("t.Vi <> 'x'", true)]
    [InlineData("t.Vi = 'AB12'", true)]
    [InlineData("t.Vi LIKE '%1%' AND t.Vi = 'ab12'", true)]
    [InlineData("t.Vi LIKE '%1%' AND t.Vi <> 'ab12'", true)]
    [InlineData("t.Vi LIKE 'a%' OR t.Vi <> 'x'", true)]
    [InlineData("t.Vi > 'a'", true)]
    [InlineData("t.Vi < 'zzz'", true)]
    [InlineData("t.Vi >= 'A'", true)]
    [InlineData("t.Vi > 'M'", true)]
    [InlineData("t.Vi > 'a' AND t.Vi < 'm'", true)]
    [InlineData("t.Vi IS NOT NULL", true)]
    [InlineData("t.Vi LIKE 'a%' AND t.Vi > 'a'", true)]
    [InlineData("t.Vi LIKE 'a%' AND t.Vi >= 'a'", true)]
    [InlineData("t.Vi LIKE 'a%' AND t.Vi < 'b'", true)]
    [InlineData("t.Vi LIKE 'a%' AND t.Vi <= 'b'", true)]
    [InlineData("t.Vi LIKE 'a%' AND t.Vi > 'b'", false)]
    [InlineData("t.Vi LIKE 'a%' AND t.Vi >= 'b'", false)]
    [InlineData("t.Vi LIKE 'a%' AND t.Vi > 'ab'", true)]
    [InlineData("t.Vi LIKE 'ab%' AND t.Vi > 'ac'", false)]
    [InlineData("t.Vi LIKE 'a%' AND t.Vi = 'ab12'", true)]
    [InlineData("t.Vi LIKE 'a%' AND t.Vi = 'b12'", false)]
    [InlineData("t.Vi LIKE 'a%' AND t.Vi <> 'x'", true)]
    [InlineData("t.Vi LIKE 'a%' AND t.Vi BETWEEN 'a' AND 'f'", true)]
    [InlineData("t.Vi LIKE '%1%' AND t.Vi > 'b'", true)]
    [InlineData("t.Vi LIKE '%1%' AND t.Vi < 'c'", true)]
    [InlineData("t.Vi LIKE '%1%' AND t.Vi BETWEEN 'a' AND 'f'", true)]
    [InlineData("t.Vi LIKE '%1%' AND t.Vi IS NOT NULL", true)]
    [InlineData("t.Vi LIKE 'a%' OR t.Vi > 'b'", true)]
    [InlineData("t.Vi LIKE 'a%' OR t.Vi IS NULL", true)]
    [InlineData("t.Vi LIKE 'a%' OR t.Vi = 'ab12'", true)]
    [InlineData("t.Vi LIKE '%1%' OR t.Vi < 'b'", true)]
    [InlineData("t.Vs LIKE 'a%' AND t.Vs > 'a'", false)]
    [InlineData("t.Vs LIKE '%1%' AND t.Vs IS NOT NULL", true)]
    [InlineData("t.Vi LIKE 'abcdefghijklmnopqrstuvwxyzabcdefghijklmnopqrstuvwxyz%'", false)]
    [InlineData("t.Vi LIKE '%a%a%a%a%a%a%a%a%a%a%a%a%a%a%a%a%a%a%a%a%a%a%a%a%a%a%a%a%a%a%a%a%a%a%a%a%a%a%a%a%a%a%a%a%a%a%a%a%'", false)]
    [InlineData("t.Vw LIKE 'a%'", false)]
    [InlineData("t.Vb LIKE 'a%'", true)]
    [InlineData("t.Vb LIKE 'A%'", true)]
    [InlineData("t.Vb LIKE '%1%'", true)]
    [InlineData("t.Vb LIKE '_a%'", true)]
    [InlineData("t.Vb LIKE 'a%1'", true)]
    [InlineData("t.Vb NOT LIKE 'a%'", true)]
    [InlineData("t.Vb LIKE 'a%' AND t.Vb LIKE '%1'", true)]
    [InlineData("t.Vb LIKE 'a%' OR t.Vb LIKE 'D%'", true)]
    [InlineData("t.Vb LIKE 'a%' AND t.Vb > 'a'", true)]
    [InlineData("t.Vb LIKE 'a%' AND t.Vb IS NOT NULL", true)]
    public async Task LikeOverStringSummaryMatchesServer(string predicate, bool mustBeModelled)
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
            Assert.False(mustBeModelled, $"The estimate for '{predicate}' was declined although the string summary models it.");
            return;
        }

        Assert.InRange(ours, server * (1.0 - RelativePrecision) - 0.01, server * (1.0 + RelativePrecision) + 0.01);
    }

    [Theory]
    [InlineData("t.Vi > 'b'")]
    [InlineData("t.Vi BETWEEN 'a' AND 'c'")]
    [InlineData("t.Vi < 'b'")]
    public async Task StringRangeUnderTheSummaryTraceFlagIsDeclinedAndTheFlagChangesTheServerEstimate(string predicate)
    {
        var connStr = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(connStr).ReadAsync();
        var sql = $"SELECT 1 AS c FROM dbo.T t WHERE {predicate}";
        var plain = await JoinEstimateParityOracleTests.ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE);");
        var flagged = await JoinEstimateParityOracleTests.ServerRowsAsync(connStr, $"{sql} OPTION (RECOMPILE, QUERYTRACEON 9490);");
        Assert.NotEqual(plain, flagged);
        var flaggedSql = $"{sql} OPTION (QUERYTRACEON 9490)";
        Assert.Throws<InvalidOperationException>(() =>
            JoinEstimateParityOracleTests.OurJoinRows(flaggedSql, catalog, SilentScan.Core.Optimizer.Cardinality.CardinalityModelOptions.From(catalog, ((Microsoft.SqlServer.TransactSql.ScriptDom.SelectStatement)((Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript)SilentScan.Core.Parsing.SqlScriptParser.ParseText("j.sql", flaggedSql).Fragment!).Batches[0].Statements[0]).OptimizerHints)));
        var ours = JoinEstimateParityOracleTests.OurJoinRows(sql, catalog, SilentScan.Core.Optimizer.Cardinality.CardinalityModelOptions.From(catalog));
        Assert.InRange(ours, plain * (1.0 - RelativePrecision) - 0.01, plain * (1.0 + RelativePrecision) + 0.01);
    }
}
