using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

public sealed class MonotoneFunctionEstimateDatabase : IAsyncLifetime
{
    public static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    public string DatabaseName { get; } = $"{nameof(MonotoneFunctionEstimateOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(DatabaseName);
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.MF (
                Id INT IDENTITY PRIMARY KEY, n INT NOT NULL, k INT NOT NULL, d DATE NOT NULL, dtm DATETIME NOT NULL,
                m DECIMAL(10,2) NOT NULL, f FLOAT NOT NULL, s VARCHAR(10) NOT NULL, v VARCHAR(10) NOT NULL);
            GO
            WITH x AS (SELECT TOP (100000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS i
                       FROM sys.all_columns a CROSS JOIN sys.all_columns b)
            INSERT dbo.MF (n, k, d, dtm, m, f, s, v)
            SELECT i % 100,
                   i % 50,
                   DATEADD(DAY, (i % 100) * 10, CAST('20200101' AS DATE)),
                   DATEADD(HOUR, (i % 100) * 7, CAST('20200101' AS DATETIME)),
                   (i % 100) / 4.0,
                   i % 100,
                   CHAR(97 + (i % 100) / 10) + CHAR(97 + i % 10),
                   CAST(i % 100 AS VARCHAR(10))
            FROM x;
            GO
            CREATE STATISTICS s_n ON dbo.MF (n) WITH FULLSCAN;
            CREATE STATISTICS s_k ON dbo.MF (k) WITH FULLSCAN;
            CREATE STATISTICS s_d ON dbo.MF (d) WITH FULLSCAN;
            CREATE STATISTICS s_dtm ON dbo.MF (dtm) WITH FULLSCAN;
            CREATE STATISTICS s_m ON dbo.MF (m) WITH FULLSCAN;
            CREATE STATISTICS s_f ON dbo.MF (f) WITH FULLSCAN;
            CREATE STATISTICS s_s ON dbo.MF (s) WITH FULLSCAN;
            CREATE STATISTICS s_v ON dbo.MF (v) WITH FULLSCAN;
            """,
            DatabaseName);
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(DatabaseName);
}

[Trait("Category", "Oracle")]
public sealed class MonotoneFunctionEstimateOracleTests(MonotoneFunctionEstimateDatabase database)
    : IClassFixture<MonotoneFunctionEstimateDatabase>
{
    private static readonly string[] Predicates =
    [
        "YEAR(d) = 2020", "YEAR(d) > 2020", "DATEPART(year, d) = 2021", "DATEPART(month, d) = 3", "MONTH(d) = 3",
        "DATEADD(day, 1, d) = '20200112'", "DATEADD(day, 1, d) > '20210101'", "DATEADD(day, 1 + 1, d) > '20210101'",
        "DATEADD(month, 1, d) >= '20210101' AND DATEADD(month, 1, d) < '20220101'",
        "DATEDIFF(day, '20200101', d) = 100", "DATEDIFF(day, '20200101', d) > 500", "DATEDIFF(day, d, '20220101') > 500",
        "DATEDIFF(month, '20200101', d) = 3", "DATEDIFF(year, d, '20220101') = 1",
        "FLOOR(m) = 3", "CEILING(m) = 3", "ROUND(m, 0) = 3", "ROUND(n, -1) = 30", "SIGN(n) = 1", "SQRT(n) > 5",
        "EXP(m) > 1000", "LOG(n + 1) > 3", "LOG10(f + 1) > 1", "POWER(n, 2) = 100", "DEGREES(f) > 1000", "RADIANS(f) > 1",
        "ATAN(f) > 1.5", "LEFT(s, 1) = 'a'", "SUBSTRING(s, 1, 1) = 'c'", "LEFT(s, 1) > 'e'", "LEFT(s, 2) = 'bd'",
        "YEAR(dtm) = 2020", "DATEADD(hour, 1, dtm) > '20200110'", "FLOOR(SQRT(n)) = 3",
        "LEN(v) = 2", "LEN(v) <> 2", "LEN(v) > 2", "LEN(v) IN (1, 2)", "LEN(v) NOT IN (1, 2)", "LTRIM(v) = '5'",
        "v = 5 AND k = 3", "YEAR(d) = 2020 OR YEAR(d) = 2021", "YEAR(d) IN (2020, 2021)", "YEAR(d) <> 2020",
    ];

    public static TheoryData<string, bool> Cases()
    {
        var cases = new TheoryData<string, bool>();
        foreach (var predicate in Predicates)
        {
            cases.Add(predicate, false);
            cases.Add(predicate, true);
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task MonotoneFunctionEstimatesMatchTheServer(string predicate, bool legacy)
    {
        var connectionString = MonotoneFunctionEstimateDatabase.Options.BuildConnectionString(database.DatabaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var (model, option) = legacy
            ? (CardinalityModelOptions.Legacy(170), "OPTION (RECOMPILE, USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION'))")
            : (CardinalityModelOptions.New(170), "OPTION (RECOMPILE)");
        var sql = $"SELECT Id FROM dbo.MF WHERE {predicate} {option};";
        var select = (SelectStatement)((TSqlScript)SqlScriptParser.ParseText("q.sql", sql).Fragment!).Batches[0].Statements[0];
        var bound = SqlAlgebrizer.Bind(select, catalog);
        var converted = ComparisonConstantConversion.Apply(bound.Root, bound.ColRefs);
        var filter = Assert.IsType<RelSelect>(Assert.IsType<RelProject>(converted).Child);
        var get = Assert.IsType<RelGet>(filter.Child);

        var (rows, _) = SingleTableCeCalculator.EstimateSelect(
            EngineStatsState.FromTable(get.Table, get.ColumnBindings, bound.ColRefs, catalog, model),
            filter.Predicate,
            bound.ColRefs,
            model);

        await CardinalityEstimatorParityOracleTests.AssertParityAsync(connectionString, sql, rows, 0.02);
    }
}
