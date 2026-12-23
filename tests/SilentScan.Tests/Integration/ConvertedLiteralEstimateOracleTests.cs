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

public sealed class ConvertedLiteralEstimateDatabase : IAsyncLifetime
{
    public static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    public string DatabaseName { get; } = $"{nameof(ConvertedLiteralEstimateOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(DatabaseName);
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.DD (
                Id INT IDENTITY PRIMARY KEY, dt DATE NOT NULL, d2 DATETIME2 NOT NULL, tm TIME NOT NULL, n INT NOT NULL,
                v VARCHAR(10) NOT NULL, dtm DATETIME NOT NULL, sdt SMALLDATETIME NOT NULL, dto DATETIMEOFFSET NOT NULL,
                bi BIGINT NOT NULL, si SMALLINT NOT NULL, ti TINYINT NOT NULL, b BIT NOT NULL, dc DECIMAL(10,2) NOT NULL,
                mn MONEY NOT NULL, r REAL NOT NULL, f FLOAT NOT NULL);
            GO
            WITH x AS (SELECT TOP (100000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS i
                       FROM sys.all_columns a CROSS JOIN sys.all_columns b)
            INSERT dbo.DD (dt, d2, tm, n, v, dtm, sdt, dto, bi, si, ti, b, dc, mn, r, f)
            SELECT DATEADD(DAY, i % 730, CAST('20200101' AS DATE)),
                   DATEADD(HOUR, i % 17000, CAST('20200101' AS DATETIME2)),
                   DATEADD(HOUR, i % 24, CAST('00:00' AS TIME)),
                   i % 100,
                   CAST(i % 100 AS VARCHAR(10)),
                   DATEADD(HOUR, i % 17000, CAST('20200101' AS DATETIME)),
                   DATEADD(HOUR, i % 17000, CAST('20200101' AS SMALLDATETIME)),
                   DATEADD(HOUR, i % 17000, CAST('2020-01-01 00:00 +00:00' AS DATETIMEOFFSET)),
                   i % 100, i % 100, i % 100, i % 2, (i % 100) / 4.0, (i % 100) / 4.0, (i % 100) / 4.0, (i % 100) / 4.0
            FROM x;
            GO
            CREATE STATISTICS s_dt ON dbo.DD (dt) WITH FULLSCAN;
            CREATE STATISTICS s_d2 ON dbo.DD (d2) WITH FULLSCAN;
            CREATE STATISTICS s_tm ON dbo.DD (tm) WITH FULLSCAN;
            CREATE STATISTICS s_n ON dbo.DD (n) WITH FULLSCAN;
            CREATE STATISTICS s_v ON dbo.DD (v) WITH FULLSCAN;
            CREATE STATISTICS s_dtm ON dbo.DD (dtm) WITH FULLSCAN;
            CREATE STATISTICS s_sdt ON dbo.DD (sdt) WITH FULLSCAN;
            CREATE STATISTICS s_dto ON dbo.DD (dto) WITH FULLSCAN;
            CREATE STATISTICS s_bi ON dbo.DD (bi) WITH FULLSCAN;
            CREATE STATISTICS s_si ON dbo.DD (si) WITH FULLSCAN;
            CREATE STATISTICS s_ti ON dbo.DD (ti) WITH FULLSCAN;
            CREATE STATISTICS s_b ON dbo.DD (b) WITH FULLSCAN;
            CREATE STATISTICS s_dc ON dbo.DD (dc) WITH FULLSCAN;
            CREATE STATISTICS s_mn ON dbo.DD (mn) WITH FULLSCAN;
            CREATE STATISTICS s_r ON dbo.DD (r) WITH FULLSCAN;
            CREATE STATISTICS s_f ON dbo.DD (f) WITH FULLSCAN;
            UPDATE STATISTICS dbo.DD WITH FULLSCAN;
            """,
            DatabaseName);
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(DatabaseName);
}

[Trait("Category", "Oracle")]
public sealed class ConvertedLiteralEstimateOracleTests(ConvertedLiteralEstimateDatabase database)
    : IClassFixture<ConvertedLiteralEstimateDatabase>
{
    private static readonly string[] Predicates =
    [
        "dt = '20200101'", "dt = '2020-01-01'", "dt >= '20200101' AND dt < '20210101'", "dt IN ('20200101', '20200301')",
        "dt <> '20200101'", "d2 = '2020-01-01 10:00'", "d2 > '20200601'", "tm = '10:00'", "n = '5'", "n > '5'", "v = 5",
        "dt = CAST('20200101' AS DATE)", "'20200601' < dt", "dt BETWEEN '20200101' AND '20200301'",
        "dtm = '2020-01-01 10:00:00.000'", "sdt >= '20200601'", "dto = '2020-01-01 10:00 +00:00'", "bi = '5'", "si < '5'",
        "ti IN ('5', '7')", "b = '1'", "b = 1", "dc = '1.25'", "mn = '1.25'", "r = '1.25'", "f > '1.25'",
        "v > 5", "v <> 5", "v BETWEEN 1 AND 5", "v IN (1, 5)", "v NOT IN (1, 5)", "v >= 5", "v = 5 AND n = 1",
        "v = 5 AND Id > 0", "v = 5 OR v = 6", "CONVERT(int, v) = 5", "v <> 5 AND n = 3",
        "dt >= '2020' AND dt < '2021'", "dtm > '2020'", "d2 > '2020'",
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
    public async Task ConvertedLiteralEstimatesMatchTheServer(string predicate, bool legacy)
    {
        var connectionString = ConvertedLiteralEstimateDatabase.Options.BuildConnectionString(database.DatabaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var (model, option) = legacy
            ? (CardinalityModelOptions.Legacy(170), "OPTION (RECOMPILE, USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION'))")
            : (CardinalityModelOptions.New(170), "OPTION (RECOMPILE)");
        var sql = $"SELECT Id FROM dbo.DD WHERE {predicate} {option};";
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

    [Theory]
    [InlineData("CAST(n AS DECIMAL(10,2)) = 5")]
    [InlineData("CONVERT(DECIMAL(10,2), n) > 50.5")]
    [InlineData("CAST(n AS FLOAT) = 5")]
    [InlineData("CAST(dc AS FLOAT) = 1.25")]
    [InlineData("CAST(f AS DECIMAL(10,0)) = 3")]
    [InlineData("CAST(f AS INT) = 3")]
    [InlineData("CAST(n AS DECIMAL(10,2)) BETWEEN 5 AND 10")]
    [InlineData("CAST(n AS VARCHAR(10)) = '5'")]
    [InlineData("CAST(v AS VARCHAR(20)) = '5'")]
    public async Task LegacyExplicitConversionOfAColumnMatchesTheServer(string predicate) =>
        await ConvertedLiteralEstimatesMatchTheServer(predicate, legacy: true);

    [Theory]
    [InlineData("LEN(v) = 2", false, false)]
    [InlineData("LEN(v) = 2", true, false)]
    [InlineData("UPPER(v) = '5'", false, false)]
    [InlineData("UPPER(v) = '5'", true, false)]
    [InlineData("LOWER(v) = '5'", false, false)]
    [InlineData("RTRIM(v) = '5'", false, false)]
    [InlineData("UPPER(v) > '5'", false, false)]
    [InlineData("ISNUMERIC(v) = 1", false, false)]
    [InlineData("MONTH(dt) = 3", false, false)]
    [InlineData("v = 5", false, true)]
    [InlineData("LEN(v) = 2", false, true)]
    [InlineData("LEN(v) <> 2", true, false)]
    [InlineData("LEN(v) > 2", true, false)]
    [InlineData("LEN(v) IN (1, 2)", true, false)]
    [InlineData("LEN(v) NOT IN (1, 2)", true, false)]
    [InlineData("LTRIM(v) = '5'", true, false)]
    [InlineData("MONTH(dt) = 3", true, false)]
    [InlineData("DATEPART(month, dt) = 3", true, false)]
    public async Task HiddenColumnEstimatesMatchTheServer(string predicate, bool legacy, bool noTrivialPlan)
    {
        var connectionString = ConvertedLiteralEstimateDatabase.Options.BuildConnectionString(database.DatabaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var model = legacy ? CardinalityModelOptions.Legacy(170) : CardinalityModelOptions.New(170);
        var hint = legacy ? ", USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION')" : string.Empty;
        var flag = noTrivialPlan ? ", QUERYTRACEON 8757" : string.Empty;
        var sql = $"SELECT Id FROM dbo.DD WHERE {predicate} OPTION (RECOMPILE{hint}{flag});";
        var select = (SelectStatement)((TSqlScript)SqlScriptParser.ParseText("q.sql", sql).Fragment!).Batches[0].Statements[0];
        var bound = SqlAlgebrizer.Bind(select, catalog);
        var converted = ComparisonConstantConversion.Apply(bound.Root, bound.ColRefs, noTrivialPlan);
        var filter = Assert.IsType<RelSelect>(Assert.IsType<RelProject>(converted).Child);
        var get = Assert.IsType<RelGet>(filter.Child);

        var (rows, _) = SingleTableCeCalculator.EstimateSelect(
            EngineStatsState.FromTable(get.Table, get.ColumnBindings, bound.ColRefs, catalog, model),
            filter.Predicate,
            bound.ColRefs,
            model);

        await CardinalityEstimatorParityOracleTests.AssertParityAsync(connectionString, sql, rows, 0.02);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConvertedEqualityBelowAJoinMatchesTheServer(bool legacy)
    {
        var connectionString = ConvertedLiteralEstimateDatabase.Options.BuildConnectionString(database.DatabaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var (model, option) = legacy
            ? (CardinalityModelOptions.Legacy(170), "OPTION (RECOMPILE, USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION'))")
            : (CardinalityModelOptions.New(170), "OPTION (RECOMPILE)");
        var sql = $"SELECT a.Id FROM dbo.DD a JOIN dbo.DD b ON a.Id = b.Id WHERE a.v = 5 {option};";
        var select = (SelectStatement)((TSqlScript)SqlScriptParser.ParseText("q.sql", sql).Fragment!).Batches[0].Statements[0];
        var bound = SqlAlgebrizer.Bind(select, catalog);
        var converted = ComparisonConstantConversion.Apply(bound.Root, bound.ColRefs);
        var filter = Assert.IsType<RelSelect>(Assert.IsType<RelProject>(converted).Child);
        var get = Assert.IsType<RelGet>(Assert.IsType<RelJoin>(filter.Child).Left);

        var (rows, _) = SingleTableCeCalculator.EstimateSelect(
            EngineStatsState.FromTable(get.Table, get.ColumnBindings, bound.ColRefs, catalog, model),
            filter.Predicate,
            bound.ColRefs,
            model);

        await CardinalityEstimatorParityOracleTests.AssertParityAsync(connectionString, sql, rows, 0.02);
    }
}
