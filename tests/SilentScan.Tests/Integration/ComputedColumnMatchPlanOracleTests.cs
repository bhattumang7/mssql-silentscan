using System.Globalization;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Lineage;
using SilentScan.Core.Optimizer.Algebrizer;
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

    private readonly string _forcedDatabaseName = $"{nameof(ComputedColumnMatchPlanOracleTests)}_Forced_{Guid.NewGuid():N}";

    private const string LiteralShapes = """
        CREATE TABLE dbo.PC_T (A INT NOT NULL CONSTRAINT PK_PC_T PRIMARY KEY, B INT NOT NULL, D DATE NOT NULL, S VARCHAR(20) NOT NULL, J VARCHAR(100) NOT NULL, Pad CHAR(200) NOT NULL,
            Jr AS JSON_VALUE(J, '$.a'), Nest AS ISNULL(B, 0) + 1,
            Away AS ABS(B - 5), Cvt AS CONVERT(VARCHAR(30), D, 112), Cst AS CAST(B + 1 AS BIGINT), Lft AS LEFT(S, 3), Dad AS DATEADD(day, 1, D),
            Sum1 AS B + 1, Orr AS B | 3, Pick AS CHOOSE(B % 3 + 1, 10, 20, 30), Pos AS IIF(B > 1, B, 0), Cas AS CASE WHEN B > 2 THEN B ELSE 0 END,
            Mask AS B & 1023, Sx AS S + 'x', Txt AS CONVERT(VARCHAR(12), B), Flip AS B ^ 3,
            Yr AS DATEPART(year, D), Isn AS ISNULL(B, 0));
        GO
        INSERT dbo.PC_T (A, B, D, S, J, Pad)
        SELECT n, n % 1000, DATEADD(day, n % 700, '20200101'), CONCAT('s', n % 500), CONCAT('{"a":"v', n % 500, '"}'), 'x'
        FROM (SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_columns a CROSS JOIN sys.all_columns b) v;
        GO
        CREATE INDEX IX_PC_Jr ON dbo.PC_T (Jr);
        CREATE INDEX IX_PC_Nest ON dbo.PC_T (Nest);
        CREATE INDEX IX_PC_Away ON dbo.PC_T (Away);
        CREATE INDEX IX_PC_Cvt ON dbo.PC_T (Cvt);
        CREATE INDEX IX_PC_Cst ON dbo.PC_T (Cst);
        CREATE INDEX IX_PC_Lft ON dbo.PC_T (Lft);
        CREATE INDEX IX_PC_Dad ON dbo.PC_T (Dad);
        CREATE INDEX IX_PC_Sum1 ON dbo.PC_T (Sum1);
        CREATE INDEX IX_PC_Orr ON dbo.PC_T (Orr);
        CREATE INDEX IX_PC_Pick ON dbo.PC_T (Pick);
        CREATE INDEX IX_PC_Pos ON dbo.PC_T (Pos);
        CREATE INDEX IX_PC_Cas ON dbo.PC_T (Cas);
        CREATE INDEX IX_PC_Mask ON dbo.PC_T (Mask);
        CREATE INDEX IX_PC_Sx ON dbo.PC_T (Sx);
        CREATE INDEX IX_PC_Txt ON dbo.PC_T (Txt);
        CREATE INDEX IX_PC_Flip ON dbo.PC_T (Flip);
        CREATE INDEX IX_PC_Yr ON dbo.PC_T (Yr);
        CREATE INDEX IX_PC_Isn ON dbo.PC_T (Isn);
        """;

    private DatabaseCatalog? _forcedCatalog;

    public string ForcedConnectionString => Options.BuildConnectionString(_forcedDatabaseName);

    public DatabaseCatalog ForcedCatalog => _forcedCatalog ?? throw new InvalidOperationException("The database is not set up.");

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
        await new ScriptDeployer(Options).DeployAsync(LiteralShapes, _databaseName);
        _catalog = await new LiveCatalogReader(ConnectionString).ReadAsync();

        await new DatabaseProvisioner(Options).CreateFreshAsync(_forcedDatabaseName);
        await new ScriptDeployer(Options).DeployAsync(
            LiteralShapes + "\nGO\nALTER DATABASE CURRENT SET PARAMETERIZATION FORCED;",
            _forcedDatabaseName);
        _forcedCatalog = await new LiveCatalogReader(ForcedConnectionString).ReadAsync();
        _forcedCatalog.IsParameterizationForced = true;
    }

    public async Task DisposeAsync()
    {
        await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);
        await new DatabaseProvisioner(Options).DropIfExistsAsync(_forcedDatabaseName);
    }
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
    [InlineData("SELECT A FROM dbo.HR_T WHERE B IS NULL OPTION (RECOMPILE)")]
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

    [Theory]
    [InlineData("IX_PC_Away", "ABS(B - 5) = 3")]
    [InlineData("IX_PC_Cst", "CAST(B + 1 AS BIGINT) = 5")]
    [InlineData("IX_PC_Pos", "IIF(B > 1, B, 0) = 5")]
    [InlineData("IX_PC_Cas", "CASE WHEN B > 2 THEN B ELSE 0 END = 5")]
    [InlineData("IX_PC_Mask", "B & 1023 = 5")]
    [InlineData("IX_PC_Sum1", "B + 1 = 5")]
    [InlineData("IX_PC_Sx", "S + 'x' = 'abx'")]
    [InlineData("IX_PC_Cvt", "CONVERT(VARCHAR(30), D, 112) = '20200105'")]
    [InlineData("IX_PC_Txt", "CONVERT(VARCHAR(12), B) = '5'")]
    [InlineData("IX_PC_Lft", "LEFT(S, 3) = 's12'")]
    [InlineData("IX_PC_Dad", "DATEADD(day, 1, D) = '20200105'")]
    [InlineData("IX_PC_Pick", "CHOOSE(B % 3 + 1, 10, 20, 30) = 20")]
    [InlineData("IX_PC_Sum1", "B + 1 = 5 AND RIGHT(S, 2) = 's1'")]
    [InlineData("IX_PC_Yr", "DATEPART(year, D) = 2020")]
    [InlineData("IX_PC_Yr", "DATEPART(yy, D) = 2020")]
    [InlineData("IX_PC_Yr", "YEAR(D) = 2020")]
    [InlineData("IX_PC_Isn", "ISNULL(B, 0) = 5")]
    [InlineData("IX_PC_Sum1", "ISNULL(B, 0) + 1 = 5")]
    [InlineData("IX_PC_Jr", "JSON_VALUE(J, '$.a') = 'v12'")]
    public async Task ComputedColumnIsMatchedExactlyWhereTheServerSeeksItUnderSimpleParameterization(string index, string predicate) =>
        await AssertMatchAgreesAsync(database.ConnectionString, database.Catalog, index, predicate);

    [Theory]
    [InlineData("IX_PC_Away", "ABS(B - 5) = 3")]
    [InlineData("IX_PC_Cvt", "CONVERT(VARCHAR(30), D, 112) = '20200105'")]
    [InlineData("IX_PC_Cst", "CAST(B + 1 AS BIGINT) = 5")]
    [InlineData("IX_PC_Sum1", "B + 1 = 7")]
    [InlineData("IX_PC_Lft", "LEFT(S, 3) = 's12'")]
    [InlineData("IX_PC_Dad", "DATEADD(day, 1, D) = '20200105'")]
    [InlineData("IX_PC_Pos", "IIF(B > 1, B, 0) = 7")]
    [InlineData("IX_PC_Mask", "B & 1023 = 7")]
    [InlineData("IX_PC_Orr", "B | 3 = 7")]
    [InlineData("IX_PC_Flip", "B ^ 3 = 7")]
    [InlineData("IX_PC_Yr", "DATEPART(year, D) = 2020")]
    [InlineData("IX_PC_Yr", "YEAR(D) = 2020")]
    [InlineData("IX_PC_Isn", "ISNULL(B, 0) = 5")]
    [InlineData("IX_PC_Jr", "JSON_VALUE(J, '$.a') = 'v12'")]
    public async Task ComputedColumnIsMatchedExactlyWhereTheServerSeeksItUnderForcedParameterization(string index, string predicate) =>
        await AssertMatchAgreesAsync(database.ForcedConnectionString, database.ForcedCatalog, index, predicate);

    private static async Task AssertMatchAgreesAsync(string connectionString, DatabaseCatalog catalog, string index, string predicate)
    {
        var query = $"SELECT A FROM dbo.PC_T WITH (FORCESEEK) WHERE {predicate}";
        var server = await ServerOutcomeAsync(connectionString, query);
        var script = (TSqlScript)SqlScriptParser.ParseText("query", query).Fragment!;
        var statement = script.Batches[0].Statements[0];
        var bound = SqlAlgebrizer.Bind(statement, catalog, null);
        var unmatched = IsNullFunctionFold.Apply(bound.Root, bound.ColRefs);
        var matched = !Equals(ComputedColumnMatching.Apply(bound, statement, catalog, null), unmatched);

        Assert.True(
            server.Contains($"Index Seek {index} ", StringComparison.Ordinal) == matched,
            $"{query}\n  server {server}\n  matched {matched}");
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
