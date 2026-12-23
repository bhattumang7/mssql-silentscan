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

public sealed class CaseHistogramDatabase : IAsyncLifetime
{
    public static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    public string DatabaseName { get; } = $"{nameof(CaseHistogramOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(DatabaseName);
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.W8S_Case (Id int NOT NULL PRIMARY KEY, Sel int NOT NULL, A int NOT NULL, B int NOT NULL, SA varchar(10) NOT NULL, SB varchar(10) NOT NULL);
            GO
            INSERT dbo.W8S_Case (Id, Sel, A, B, SA, SB)
            SELECT n, n % 10, (n / 10) % 100, (n / 10) % 50, CONCAT('a', RIGHT(CONCAT('0', (n / 10) % 100), 2)), CONCAT('a', RIGHT(CONCAT('0', (n / 10) % 50), 2))
            FROM (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) AS s;
            GO
            CREATE STATISTICS S_Sel ON dbo.W8S_Case (Sel) WITH FULLSCAN;
            CREATE STATISTICS S_A ON dbo.W8S_Case (A) WITH FULLSCAN;
            CREATE STATISTICS S_B ON dbo.W8S_Case (B) WITH FULLSCAN;
            CREATE STATISTICS S_SA ON dbo.W8S_Case (SA) WITH FULLSCAN;
            CREATE STATISTICS S_SB ON dbo.W8S_Case (SB) WITH FULLSCAN;
            """,
            DatabaseName);
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(DatabaseName);
}

[Trait("Category", "Oracle")]
public sealed class CaseHistogramOracleTests(CaseHistogramDatabase database) : IClassFixture<CaseHistogramDatabase>
{
    private const string Numbers = "CASE WHEN Sel < 3 THEN A ELSE B END";

    private const string Texts = "CASE WHEN Sel < 3 THEN SA ELSE SB END";

    [Theory]
    [InlineData(Numbers + " = 7", false)]
    [InlineData(Numbers + " BETWEEN 10 AND 19", false)]
    [InlineData(Numbers + " >= 10 AND " + Numbers + " <= 19", false)]
    [InlineData(Numbers + " < 10", false)]
    [InlineData(Numbers + " > 90", false)]
    [InlineData(Texts + " LIKE 'a1%'", false)]
    [InlineData(Texts + " = 'a07'", false)]
    [InlineData(Texts + " LIKE '%1%'", false)]
    [InlineData("CASE WHEN Sel < 3 THEN A + 1 ELSE B END = 7", false)]
    [InlineData("CASE WHEN Sel < 3 THEN A ELSE 15 END BETWEEN 10 AND 19", false)]
    [InlineData("CASE WHEN Sel < 3 THEN A ELSE 15 END = 15", false)]
    [InlineData(Numbers + " IN (3, 5, 70)", false)]
    [InlineData(Numbers + " <> 7", false)]
    [InlineData(Numbers + " = Sel", false)]
    [InlineData("COALESCE(NULLIF(A, 5), B) = 7", false)]
    [InlineData(Numbers + " IS NULL", false)]
    [InlineData("CASE Sel WHEN 1 THEN 'x' WHEN 2 THEN 'y' ELSE 'z' END = 'y'", false)]
    [InlineData(Numbers + " = @v", false)]
    [InlineData(Numbers + " < 10", true)]
    [InlineData(Numbers + " > 90", true)]
    [InlineData("CASE WHEN Sel < 3 THEN A ELSE 15 END BETWEEN 10 AND 19", true)]
    [InlineData("CASE Sel WHEN 1 THEN 'x' WHEN 2 THEN 'y' ELSE 'z' END = 'y'", true)]
    [InlineData(Numbers + " = 7", true)]
    [InlineData("CASE WHEN Sel < 3 THEN A ELSE 15 END = 15", true)]
    [InlineData(Numbers + " >= 10 AND " + Numbers + " <= 19", true)]
    [InlineData(Numbers + " BETWEEN 10 AND 19", true)]
    [InlineData(Texts + " LIKE 'a1%'", true)]
    [InlineData(Texts + " = 'a07'", true)]
    [InlineData(Texts + " LIKE '%1%'", true)]
    [InlineData("CASE WHEN Sel < 3 THEN A + 1 ELSE B END = 7", true)]
    [InlineData(Numbers + " IN (3, 5, 70)", true)]
    [InlineData(Numbers + " <> 7", true)]
    [InlineData(Numbers + " = Sel", true)]
    [InlineData("COALESCE(NULLIF(A, 5), B) = 7", true)]
    [InlineData(Numbers + " IS NULL", true)]
    [InlineData(Numbers + " = @v", true)]
    public Task CaseEstimatesMatchTheServer(string predicate, bool legacy) => AssertMatchesAsync(predicate, legacy);

    private async Task AssertMatchesAsync(string predicate, bool legacy)
    {
        var connectionString = CaseHistogramDatabase.Options.BuildConnectionString(database.DatabaseName);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var model = legacy ? CardinalityModelOptions.Legacy(170) : CardinalityModelOptions.New(170);
        var unknownValue = predicate.Contains("@v", StringComparison.Ordinal);
        var hint = (legacy, unknownValue) switch
        {
            (true, true) => " OPTION (USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION'))",
            (true, false) => " OPTION (RECOMPILE, USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION'))",
            (false, true) => string.Empty,
            (false, false) => " OPTION (RECOMPILE)",
        };
        var declaration = unknownValue ? "DECLARE @v int = 7; " : string.Empty;
        var sql = $"{declaration}SELECT Id FROM dbo.W8S_Case WHERE {predicate}{hint};";
        var statements = ((TSqlScript)SqlScriptParser.ParseText("q.sql", sql).Fragment!).Batches[0].Statements;
        var bound = SqlAlgebrizer.Bind((SelectStatement)statements[^1], catalog);
        var filter = Assert.IsType<RelSelect>(Assert.IsType<RelProject>(bound.Root).Child);
        var get = Assert.IsType<RelGet>(filter.Child);

        var (rows, _) = SingleTableCeCalculator.EstimateSelect(
            EngineStatsState.FromTable(get.Table, get.ColumnBindings, bound.ColRefs, catalog, model),
            filter.Predicate,
            bound.ColRefs,
            model);

        await CardinalityEstimatorParityOracleTests.AssertParityAsync(connectionString, sql, rows, 0.001);
    }
}
