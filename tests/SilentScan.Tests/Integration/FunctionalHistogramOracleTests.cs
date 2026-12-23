using System.Globalization;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Parsing;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

public sealed class FunctionalHistogramDatabase : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private readonly string _databaseName = $"{nameof(FunctionalHistogramOracleTests)}_{Guid.NewGuid():N}";

    private DatabaseCatalog? _catalog;

    public string ConnectionString => Options.BuildConnectionString(_databaseName);

    public DatabaseCatalog Catalog => _catalog ?? throw new InvalidOperationException("The database is not set up.");

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.FH (Id int NOT NULL PRIMARY KEY, A int NOT NULL, M decimal(9,2) NOT NULL, D date NOT NULL, Pad char(100) NOT NULL);
            GO
            WITH n AS (SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS i FROM sys.all_columns a CROSS JOIN sys.all_columns b)
            INSERT dbo.FH (Id, A, M, D, Pad)
            SELECT i,
                   CASE WHEN i <= 8000 THEN 1 WHEN i <= 12000 THEN 5 WHEN i <= 14000 THEN 50 ELSE i % 1000 END,
                   CASE WHEN i <= 8000 THEN 1.50 WHEN i <= 12000 THEN 5.25 ELSE (i % 700) / 4.0 END,
                   DATEADD(day, CASE WHEN i <= 8000 THEN 0 WHEN i <= 12000 THEN 30 ELSE i % 500 END, '2020-01-01'),
                   'x'
            FROM n;
            GO
            CREATE STATISTICS S_A ON dbo.FH (A) WITH FULLSCAN;
            CREATE STATISTICS S_M ON dbo.FH (M) WITH FULLSCAN;
            CREATE STATISTICS S_D ON dbo.FH (D) WITH FULLSCAN;
            GO
            CREATE TABLE dbo.FC (Id int IDENTITY NOT NULL PRIMARY KEY, n int NOT NULL, d date NOT NULL);
            GO
            WITH x AS (SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS r FROM sys.all_columns a CROSS JOIN sys.all_columns b)
            INSERT dbo.FC (n, d)
            SELECT CASE WHEN r <= 100 THEN 5 WHEN r <= 300 THEN 10 ELSE 20 END,
                   CASE WHEN r <= 100 THEN '20200101' WHEN r <= 300 THEN '20200301' ELSE '20210101' END
            FROM x;
            GO
            CREATE STATISTICS S_N ON dbo.FC (n) WITH FULLSCAN;
            CREATE STATISTICS S_D ON dbo.FC (d) WITH FULLSCAN;
            """,
            _databaseName);
        _catalog = await new LiveCatalogReader(ConnectionString).ReadAsync();
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);
}

[Trait("Category", "Oracle")]
public sealed class FunctionalHistogramOracleTests(FunctionalHistogramDatabase database) : IClassFixture<FunctionalHistogramDatabase>
{
    private static readonly XNamespace Plan = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    public static TheoryData<int, string, bool> Predicates => new()
    {
        { 170, "A + 0 = 5", true },
        { 170, "A + 10 = 15", true },
        { 170, "A - 3 = 2", true },
        { 170, "A - 3 < 47", true },
        { 170, "-A = -5", true },
        { 170, "-A < -50", true },
        { 170, "-A BETWEEN -500 AND -5", true },
        { 170, "A * 3 = 15", true },
        { 170, "A * 3 < 151", true },
        { 170, "A * -2 = -10", true },
        { 170, "A * -2 > -101", true },
        { 170, "A * 0 = 0", true },
        { 170, "A * 0 = 5", true },
        { 170, "A / 10 = 0", true },
        { 170, "A / 10 = 5", true },
        { 170, "A / 10 < 5", true },
        { 170, "A / 10 BETWEEN 1 AND 20", true },
        { 170, "A / -10 = -5", true },
        { 170, "100 - A = 95", true },
        { 170, "100 - A < 50", true },
        { 170, "100 - A BETWEEN 0 AND 99", true },
        { 170, "100 / A = 20", true },
        { 170, "A % 10 = 5", true },
        { 170, "A % 10 < 5", true },
        { 170, "(A + 1) * 2 = 12", true },
        { 170, "-(A / 10) = -5", true },
        { 170, "M + 0 = 5.25", true },
        { 170, "M + 1 < 10", true },
        { 170, "M * 2 = 10.50", true },
        { 170, "M * -1 = -5.25", true },
        { 170, "M / 3 < 2", true },
        { 170, "10 - M > 4.75", true },
        { 170, "M BETWEEN 1 AND 6", true },
        { 170, "M * 2 BETWEEN 2 AND 12", true },
        { 170, "DATEADD(day, 1, D) = '2020-01-02'", true },
        { 170, "DATEADD(day, 30, D) < '2020-03-01'", true },
        { 170, "DATEADD(month, 1, D) BETWEEN '2020-02-01' AND '2020-03-01'", true },
        { 110, "A + 0 = 5", true },
        { 110, "A + 10 = 15", true },
        { 110, "A - 3 = 2", true },
        { 110, "A - 3 < 47", true },
        { 110, "-A = -5", true },
        { 110, "-A < -50", true },
        { 110, "-A BETWEEN -500 AND -5", true },
        { 110, "A * 3 = 15", true },
        { 110, "A * 3 < 151", true },
        { 110, "A * -2 = -10", true },
        { 110, "A * -2 > -101", true },
        { 110, "A * 0 = 0", true },
        { 110, "A * 0 = 5", true },
        { 110, "A / 10 = 0", true },
        { 110, "A / 10 = 5", true },
        { 110, "A / 10 < 5", true },
        { 110, "A / 10 BETWEEN 1 AND 20", true },
        { 110, "A / -10 = -5", true },
        { 110, "100 - A = 95", true },
        { 110, "100 - A < 50", true },
        { 110, "100 - A BETWEEN 0 AND 99", true },
        { 110, "100 / A = 20", true },
        { 110, "A % 10 = 5", true },
        { 110, "A % 10 < 5", true },
        { 110, "(A + 1) * 2 = 12", true },
        { 110, "-(A / 10) = -5", true },
        { 110, "M + 0 = 5.25", true },
        { 110, "M + 1 < 10", false },
        { 110, "M * 2 = 10.50", true },
        { 110, "M * -1 = -5.25", true },
        { 110, "M / 3 < 2", true },
        { 110, "10 - M > 4.75", true },
        { 110, "M BETWEEN 1 AND 6", true },
        { 110, "M * 2 BETWEEN 2 AND 12", false },
        { 110, "DATEADD(day, 1, D) = '2020-01-02'", true },
        { 110, "DATEADD(day, 30, D) < '2020-03-01'", true },
        { 110, "DATEADD(month, 1, D) BETWEEN '2020-02-01' AND '2020-03-01'", true },
    };

    public static TheoryData<string> ExclusionAndCombinationPredicates => new()
    {
        "YEAR(d) <> 2020",
        "YEAR(d) <> 2021",
        "YEAR(d) NOT IN (2020, 2021)",
        "DATEDIFF(year, d, '20210101') <> 1",
        "n * 2 <> 20",
        "ROUND(n, -1) <> 10",
        "n * 2 NOT IN (10, 40)",
        "n * 2 = 10 OR n * 2 = 40",
        "n * 2 > 10 AND n * 2 < 40",
        "n * 2 >= 20 AND n < 20",
        "n / 10 = 1",
        "n / 10 <> 1",
        "n / 10 NOT IN (0, 2)",
        "n = 10 AND n * 2 > 100",
        "n * 2 = 10 OR n * 2 = 40 OR d = '20210101'",
    };

    [Theory]
    [MemberData(nameof(ExclusionAndCombinationPredicates))]
    public Task TheEstimateOfCombinedComparisonsOnFunctionsFollowsTheServer(string predicate) =>
        CompareAsync(170, predicate, $"SELECT Id FROM dbo.FC WHERE {predicate} OPTION (MAXDOP 1, RECOMPILE)", true);

    [Theory]
    [MemberData(nameof(Predicates))]
    public Task TheEstimateOfAComparisonOnAnExpressionFollowsTheServer(int level, string predicate, bool ported) =>
        CompareAsync(level, predicate, $"SELECT Id, Pad FROM dbo.FH WHERE {predicate} OPTION (MAXDOP 1, RECOMPILE)", ported);

    private async Task CompareAsync(int level, string predicate, string query, bool ported)
    {
        var server = await ServerRowsAsync(level, query);
        var options = level >= 120 ? CardinalityModelOptions.New(level) : CardinalityModelOptions.Legacy(level);
        var parsed = SqlScriptParser.ParseText("q.sql", query + ";");
        Assert.False(parsed.HasErrors);
        var statement = Assert.IsType<SelectStatement>(((TSqlScript)parsed.Fragment!).Batches[0].Statements[0]);

        var plan = CascadesEngine.Optimize(statement, database.Catalog, options, CostModelContext.Serial()).Plan;
        if (plan is null)
        {
            Assert.False(ported, $"{predicate} is listed as ported but no plan was built.");
            return;
        }

        var ours = plan.EstimatedRows;

        var tolerance = Math.Max(0.01, server * 0.00001);
        if (ported)
        {
            Assert.InRange(ours, server - tolerance, server + tolerance);
        }
        else
        {
            Assert.True(Math.Abs(ours - server) > tolerance, $"{predicate} is listed as not ported but matches the server: {server}.");
        }
    }

    private async Task<double> ServerRowsAsync(int level, string query)
    {
        await using var connection = new SqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        await using (var compatibility = connection.CreateCommand())
        {
            compatibility.CommandText = string.Create(CultureInfo.InvariantCulture, $"ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = {level};");
            await compatibility.ExecuteNonQueryAsync();
        }

        await using (var on = connection.CreateCommand())
        {
            on.CommandText = "SET SHOWPLAN_XML ON;";
            await on.ExecuteNonQueryAsync();
        }

        await using var command = connection.CreateCommand();
        command.CommandText = query;
        var document = XDocument.Parse((string)(await command.ExecuteScalarAsync())!);
        return double.Parse(document.Descendants(Plan + "StmtSimple").First().Attribute("StatementEstRows")!.Value, CultureInfo.InvariantCulture);
    }
}
