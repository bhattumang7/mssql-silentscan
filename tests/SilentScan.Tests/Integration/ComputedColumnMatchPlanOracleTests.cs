using System.Globalization;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

public sealed class ComputedColumnMatchDatabase : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private readonly string _databaseName = $"{nameof(ComputedColumnMatchPlanOracleTests)}_{Guid.NewGuid():N}";

    private DatabaseCatalog? _catalog;

    public string ConnectionString => Options.BuildConnectionString(_databaseName);

    public DatabaseCatalog Catalog => _catalog ?? throw new InvalidOperationException("The database is not set up.");

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.HR_T (A INT NOT NULL CONSTRAINT PK_HR_T PRIMARY KEY CLUSTERED, B INT NOT NULL, C INT NOT NULL, S VARCHAR(20) NOT NULL, Pad CHAR(200) NOT NULL, Comp AS (B + 1) PERSISTED, Up AS UPPER(S));
            GO
            INSERT INTO dbo.HR_T (A, B, C, S, Pad)
            SELECT TOP (20000) n, n % 1000, n % 100, CONCAT(CHAR(97 + n % 26), n), 'x'
            FROM (SELECT ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b) x;
            GO
            CREATE INDEX IX_HR_B ON dbo.HR_T (B);
            CREATE INDEX IX_HR_C ON dbo.HR_T (C);
            CREATE INDEX IX_HR_Comp ON dbo.HR_T (Comp);
            CREATE INDEX IX_HR_Up ON dbo.HR_T (Up);
            UPDATE STATISTICS dbo.HR_T WITH FULLSCAN;
            GO
            CREATE PROCEDURE dbo.HR_P1 AS SELECT A FROM dbo.HR_T WITH (FORCESEEK) WHERE B + 1 = 5;
            GO
            CREATE PROCEDURE dbo.HR_P2 AS SELECT A FROM dbo.HR_T WHERE B + 1 = 5;
            """,
            _databaseName);
        _catalog = await new LiveCatalogReader(ConnectionString).ReadAsync();
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);
}

[Trait("Category", "Oracle")]
public sealed class ComputedColumnMatchPlanOracleTests(ComputedColumnMatchDatabase database) : IClassFixture<ComputedColumnMatchDatabase>
{
    private static readonly XNamespace Plan = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    [Theory]
    [InlineData("SELECT A FROM dbo.HR_T WITH (FORCESEEK) WHERE B + 1 = 5")]
    [InlineData("SELECT A FROM dbo.HR_T WHERE B + 1 = 5")]
    [InlineData("SELECT A FROM dbo.HR_T WITH (FORCESEEK) WHERE B + 1 = 5 OPTION (RECOMPILE)")]
    [InlineData("SELECT A FROM dbo.HR_T WHERE B + 1 = 5 OPTION (RECOMPILE)")]
    [InlineData("SELECT A FROM dbo.HR_T WITH (FORCESEEK) WHERE UPPER(S) = 'B1'")]
    [InlineData("SELECT A FROM dbo.HR_T WITH (FORCESEEK) WHERE upper(S) = 'B1'")]
    [InlineData("SELECT A FROM dbo.HR_T WITH (FORCESEEK) WHERE Comp = 5")]
    [InlineData("SELECT A FROM dbo.HR_T WITH (FORCESEEK) WHERE 1 + B = 5 OPTION (RECOMPILE)")]
    public async Task AdHocOutcome_MatchesSqlServer2025(string query)
    {
        var server = await ServerOutcomeAsync(database.ConnectionString, query);
        var ours = OurOutcome(query, database.Catalog, moduleName: null);

        Assert.True(server == ours, $"{query}\n  server {server}\n  optimizer {ours}");
    }

    [Theory]
    [InlineData("dbo.HR_P1", "SELECT A FROM dbo.HR_T WITH (FORCESEEK) WHERE B + 1 = 5")]
    [InlineData("dbo.HR_P2", "SELECT A FROM dbo.HR_T WHERE B + 1 = 5")]
    public async Task ProcedureOutcome_MatchesSqlServer2025(string procedure, string statement)
    {
        var server = await ServerOutcomeAsync(database.ConnectionString, $"EXEC {procedure}");
        var ours = OurOutcome(statement, database.Catalog, procedure);

        Assert.True(server == ours, $"{procedure}\n  server {server}\n  optimizer {ours}");
    }

    [Theory]
    [InlineData("SELECT A FROM dbo.HR_T WHERE B + 1 = 5")]
    [InlineData("SELECT A FROM dbo.HR_T WHERE B + 1 = 5 OPTION (RECOMPILE)")]
    [InlineData("SELECT A FROM dbo.HR_T WITH (INDEX(IX_HR_Comp)) WHERE B + 1 = 5")]
    [InlineData("DECLARE @v INT = 5; SELECT A FROM dbo.HR_T WITH (FORCESEEK) WHERE B + 1 = @v")]
    public async Task ScannerReportsThePredicateExactlyWhereTheServerDoesNotSeekTheComputedColumn(string query)
    {
        var server = await ServerOutcomeAsync(database.ConnectionString, query);
        var parsed = SqlScriptParser.ParseText("query", query + ";");

        var findings = NonSargablePredicateScanner.Scan(parsed, database.Catalog, LineageResolver.Resolve(database.Catalog, [parsed]));

        Assert.True(
            server.Contains("Index Seek IX_HR_Comp", StringComparison.Ordinal) == (findings.Count == 0),
            $"{query}\n  server {server}\n  findings {findings.Count}");
    }

    private static string OurOutcome(string sql, DatabaseCatalog catalog, string? moduleName)
    {
        var script = (TSqlScript)SqlScriptParser.ParseText("query", sql).Fragment!;
        var result = CascadesEngine.Optimize(
            script.Batches[0].Statements.OfType<SelectStatement>().Single(),
            catalog,
            CardinalityModelOptions.New(catalog.CompatibilityLevel ?? 170),
            CostModelContext.From(catalog, statementMaxDop: 1),
            moduleName: moduleName);
        if (result.ErrorNumber is { } number)
        {
            return $"Msg {number}";
        }

        return result.Plan is { } plan ? string.Join(", ", Leaves(plan).Order(StringComparer.Ordinal)) : $"no plan: {result.UnmodeledReason}";
    }

    private static IEnumerable<string> Leaves(PhysicalPlanNode node)
    {
        var access = node.Kind switch
        {
            PhysicalOperatorKind.ClusteredIndexScan => "Clustered Index Scan",
            PhysicalOperatorKind.ClusteredIndexSeek => "Clustered Index Seek",
            PhysicalOperatorKind.IndexScan => "Index Scan",
            PhysicalOperatorKind.IndexSeek => "Index Seek",
            _ => null,
        };
        return access is null
            ? node.Children.SelectMany(Leaves)
            : [string.Create(CultureInfo.InvariantCulture, $"{access} {node.Details.Index?.Name} {Math.Round(node.EstimatedRows)}")];
    }

    private static async Task<string> ServerOutcomeAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using (var on = connection.CreateCommand())
        {
            on.CommandText = "SET SHOWPLAN_XML ON;";
            await on.ExecuteNonQueryAsync();
        }

        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        string xml;
        try
        {
            xml = (string)(await command.ExecuteScalarAsync())!;
        }
        catch (SqlException exception)
        {
            return $"Msg {exception.Number}";
        }

        var accesses = XDocument.Parse(xml).Descendants(Plan + "RelOp")
            .Select(static relOp => (
                Operator: relOp.Attribute("PhysicalOp")!.Value,
                Rows: relOp.Attribute("EstimateRows")!.Value,
                Scan: relOp.Elements().FirstOrDefault(element => element.Name.LocalName is "IndexScan")))
            .Where(static entry => entry.Scan is not null && entry.Scan.Attribute("Lookup")?.Value is not ("1" or "true"))
            .Select(static entry => string.Create(
                CultureInfo.InvariantCulture,
                $"{entry.Operator} {entry.Scan!.Element(Plan + "Object")?.Attribute("Index")?.Value.Trim('[', ']')} {Math.Round(double.Parse(entry.Rows, CultureInfo.InvariantCulture))}"));
        return string.Join(", ", accesses.Order(StringComparer.Ordinal));
    }
}
