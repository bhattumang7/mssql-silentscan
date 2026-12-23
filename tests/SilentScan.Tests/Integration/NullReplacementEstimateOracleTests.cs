using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

public sealed class NullReplacementEstimateDatabase : IAsyncLifetime
{
    public static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    public string DatabaseName { get; } = $"{nameof(NullReplacementEstimateOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(DatabaseName);
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.isn (id INT IDENTITY PRIMARY KEY, c INT NULL, d INT NULL, s VARCHAR(10) NULL, dt DATE NULL);
            GO
            WITH n AS (SELECT TOP (100000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS i
                       FROM sys.all_columns a CROSS JOIN sys.all_columns b)
            INSERT dbo.isn (c, d, s, dt)
            SELECT CASE WHEN i < 20000 THEN NULL
                        WHEN i < 50000 THEN 0
                        WHEN i < 70000 THEN 5
                        WHEN i < 86000 THEN 1 + (i - 70000) / 4000
                        ELSE 6 + (i - 86000) % 1000 END,
                   CASE WHEN i % 10 = 0 THEN NULL WHEN i % 10 < 4 THEN 1 ELSE 5 END,
                   CASE WHEN i % 4 = 0 THEN NULL WHEN i % 4 = 1 THEN 'a' ELSE 'b' END,
                   CASE WHEN i % 5 = 0 THEN NULL WHEN i % 5 < 3 THEN '20200101' ELSE '20210101' END
            FROM n;
            GO
            CREATE STATISTICS s_c ON dbo.isn (c) WITH FULLSCAN;
            CREATE STATISTICS s_d ON dbo.isn (d) WITH FULLSCAN;
            CREATE STATISTICS s_s ON dbo.isn (s) WITH FULLSCAN;
            CREATE STATISTICS s_dt ON dbo.isn (dt) WITH FULLSCAN;
            """,
            DatabaseName);
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(DatabaseName);
}

[Trait("Category", "Oracle")]
public sealed class NullReplacementEstimateOracleTests(NullReplacementEstimateDatabase database)
    : IClassFixture<NullReplacementEstimateDatabase>
{
    private static readonly string[] BothEstimators =
    [
        "ISNULL(c, 0) = 0", "ISNULL(c, 0) = 5", "ISNULL(c, 0) <> 5", "ISNULL(c, 0) > 5",
        "c = 0", "c IS NULL", "c = 0 OR c IS NULL", "COALESCE(c, 0) = 0", "COALESCE(c, 0) = 5",
        "ISNULL(c, d) = 5", "COALESCE(c, d, 0) = 5", "5 < ISNULL(c, 0)",
        "ISNULL(c, 0) IN (0, 5)", "ISNULL(c, 0) BETWEEN 1 AND 5", "COALESCE(c, 0) BETWEEN 1 AND 5",
        "ISNULL(c, 0.9) = 0", "ISNULL(c, 5.9) = 5", "ISNULL(c, '7') = 7",
        "ISNULL(c, 7) = 7", "ISNULL(c, '5') = 5", "ISNULL(c, 1.5) > 1", "ISNULL(s, 5) = '5'",
        "CASE WHEN c = 0 THEN 100 WHEN c = 5 THEN 200 ELSE 300 END = 200",
        "CASE WHEN c = 0 THEN 100 WHEN c = 5 THEN 200 ELSE 300 END = 300",
        "CASE c WHEN 0 THEN 100 WHEN 5 THEN 200 ELSE c END = 3",
        "CASE WHEN c < 3 THEN 1 WHEN c < 10 THEN 2 ELSE 3 END = 2",
        "CASE WHEN c < 3 THEN 1 WHEN c < 10 THEN 2 ELSE 3 END = 3",
        "CASE WHEN c = 0 THEN 1 WHEN d = 1 THEN 2 ELSE 3 END = 2",
        "CASE WHEN d = 1 THEN c ELSE 0 END = 5",
        "IIF(c = 0, 1, 2) = 1",
        "ISNULL(s, 'a') = 'a'", "COALESCE(s, 'b') = 'a'",
        "ISNULL(dt, '20200101') = '20200101'", "COALESCE(dt, '20210101') = '20200101'",
    ];

    private static readonly string[] NewEstimatorOnly =
    [
        "COALESCE(c, d) IS NULL", "ISNULL(c, d) IS NULL", "CASE WHEN c = 0 THEN d END = 1",
    ];

    public static TheoryData<string, bool> Cases()
    {
        var cases = new TheoryData<string, bool>();
        foreach (var predicate in BothEstimators)
        {
            cases.Add(predicate, false);
            cases.Add(predicate, true);
        }

        foreach (var predicate in NewEstimatorOnly)
        {
            cases.Add(predicate, false);
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task NullReplacementEstimatesMatchTheServer(string predicate, bool legacy)
    {
        var connectionString = NullReplacementEstimateDatabase.Options.BuildConnectionString(database.DatabaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var (model, option) = legacy
            ? (CardinalityModelOptions.Legacy(170), "OPTION (RECOMPILE, USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION'))")
            : (CardinalityModelOptions.New(170), "OPTION (RECOMPILE)");
        var sql = $"SELECT id FROM dbo.isn WHERE {predicate} {option};";
        var select = (SelectStatement)((TSqlScript)SqlScriptParser.ParseText("q.sql", sql).Fragment!).Batches[0].Statements[0];
        var bound = SqlAlgebrizer.Bind(select, catalog);
        var filter = Assert.IsType<RelSelect>(Assert.IsType<RelProject>(bound.Root).Child);
        var get = Assert.IsType<RelGet>(filter.Child);

        var (rows, _) = SingleTableCeCalculator.EstimateSelect(
            EngineStatsState.FromTable(get.Table, get.ColumnBindings, bound.ColRefs, catalog, model),
            filter.Predicate,
            bound.ColRefs,
            model);

        await CardinalityEstimatorParityOracleTests.AssertParityAsync(connectionString, sql, rows, 0.02);
    }
}
