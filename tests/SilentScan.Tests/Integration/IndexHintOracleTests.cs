using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Parsing;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

public sealed class IndexHintDatabase : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private readonly string _databaseName = $"{nameof(IndexHintOracleTests)}_{Guid.NewGuid():N}";

    private DatabaseCatalog? _catalog;

    public string ConnectionString => Options.BuildConnectionString(_databaseName);

    public DatabaseCatalog Catalog => _catalog ?? throw new InvalidOperationException("The database is not set up.");

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.T (A INT NOT NULL CONSTRAINT PK_T PRIMARY KEY CLUSTERED, B INT NOT NULL, C INT NOT NULL, S INT NOT NULL, Pad CHAR(200) NOT NULL);
            CREATE TABLE dbo.H (B INT NOT NULL, C INT NOT NULL, Pad CHAR(200) NOT NULL);
            CREATE TABLE dbo.CC (A INT NOT NULL, B INT NOT NULL);
            CREATE TABLE dbo.NC (A INT NOT NULL, B INT NOT NULL);
            CREATE TABLE dbo.X (A INT NOT NULL CONSTRAINT PK_X PRIMARY KEY CLUSTERED, Doc XML NULL);
            GO
            WITH N AS (
                SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT INTO dbo.T (A, B, C, S, Pad) SELECT n, n % 1000, n % 100, n % 10, 'x' FROM N;
            GO
            INSERT INTO dbo.H (B, C, Pad) SELECT B, C, Pad FROM dbo.T;
            INSERT INTO dbo.CC (A, B) SELECT A, B FROM dbo.T;
            INSERT INTO dbo.NC (A, B) SELECT A, B FROM dbo.T;
            GO
            CREATE INDEX IX_B ON dbo.T (B);
            CREATE INDEX IX_C ON dbo.T (C);
            CREATE INDEX IX_Filtered ON dbo.T (C) WHERE S = 1;
            CREATE INDEX IX_Disabled ON dbo.T (S);
            ALTER INDEX IX_Disabled ON dbo.T DISABLE;
            CREATE NONCLUSTERED COLUMNSTORE INDEX IX_Columnstore ON dbo.NC (A, B);
            CREATE INDEX IX_Hypothetical ON dbo.T (S, B) WITH STATISTICS_ONLY = -1;
            CREATE INDEX IX_HB ON dbo.H (B);
            CREATE CLUSTERED COLUMNSTORE INDEX CCI_CC ON dbo.CC;
            CREATE PRIMARY XML INDEX PXML_X ON dbo.X (Doc);
            GO
            CREATE VIEW dbo.PlainView AS SELECT A, B FROM dbo.T;
            GO
            CREATE VIEW dbo.IndexedView WITH SCHEMABINDING AS SELECT A, B FROM dbo.T;
            GO
            CREATE UNIQUE CLUSTERED INDEX CIX_View ON dbo.IndexedView (A);
            GO
            UPDATE STATISTICS dbo.T WITH FULLSCAN;
            UPDATE STATISTICS dbo.H WITH FULLSCAN;
            """,
            _databaseName);
        _catalog = await new LiveCatalogReader(ConnectionString).ReadAsync();
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);
}

[Trait("Category", "Oracle")]
public sealed class IndexHintOracleTests(IndexHintDatabase database) : IClassFixture<IndexHintDatabase>
{
    private static readonly XNamespace Plan = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    [Theory]
    [InlineData("SELECT A FROM dbo.T WITH (INDEX(nope))")]
    [InlineData("SELECT A FROM dbo.T WITH (INDEX(99))")]
    [InlineData("SELECT A FROM dbo.T WITH (INDEX(IX_Disabled))")]
    [InlineData("SELECT A FROM dbo.T WITH (INDEX(IX_Hypothetical))")]
    [InlineData("SELECT A FROM dbo.X WITH (INDEX(PXML_X))")]
    [InlineData("SELECT A FROM dbo.T WITH (INDEX(0)) WHERE B = 5")]
    [InlineData("SELECT A FROM dbo.T WITH (INDEX(1)) WHERE A = 5")]
    [InlineData("SELECT A FROM dbo.T WITH (INDEX(IX_C))")]
    [InlineData("SELECT A FROM dbo.T WITH (INDEX(IX_B)) WHERE B = 5")]
    [InlineData("SELECT B FROM dbo.H WITH (INDEX(0)) WHERE B = 5")]
    [InlineData("SELECT B FROM dbo.H WITH (INDEX(1))")]
    [InlineData("SELECT B FROM dbo.H WITH (INDEX(0, IX_HB))")]
    [InlineData("SELECT A FROM dbo.CC WITH (INDEX(0))")]
    [InlineData("SELECT A FROM dbo.T WITH (FORCESEEK) WHERE B = 5")]
    [InlineData("SELECT A FROM dbo.T WITH (FORCESEEK)")]
    [InlineData("SELECT A FROM dbo.T WITH (INDEX(0), FORCESEEK) WHERE B = 5")]
    [InlineData("SELECT A FROM dbo.T WITH (FORCESEEK(IX_B(B))) WHERE B = 5")]
    [InlineData("SELECT A FROM dbo.T WITH (FORCESEEK(IX_B(C))) WHERE C = 5")]
    [InlineData("SELECT A FROM dbo.T WITH (FORCESEEK(IX_B(B, C))) WHERE B = 5")]
    [InlineData("SELECT A FROM dbo.NC WITH (FORCESEEK(IX_Columnstore(B))) WHERE B = 5")]
    [InlineData("SELECT C FROM dbo.T WITH (FORCESEEK) WHERE C = 5 OR B = 5")]
    [InlineData("SELECT C FROM dbo.T WITH (FORCESEEK) WHERE B = 5 OR S = 5")]
    [InlineData("SELECT A FROM dbo.T WITH (FORCESEEK) WHERE B IN (5, 6)")]
    [InlineData("SELECT A FROM dbo.T WITH (FORCESEEK) WHERE ABS(B) = 5")]
    [InlineData("SELECT A FROM dbo.T WITH (FORCESEEK(IX_B(B, A))) WHERE B = 5")]
    [InlineData("SELECT B FROM dbo.T WITH (FORCESEEK, FORCESCAN) WHERE B = 5")]
    [InlineData("SELECT B FROM dbo.T WITH (FORCESCAN, INDEX(IX_B)) WHERE C = 5")]
    [InlineData("SELECT t.C FROM dbo.H h JOIN dbo.T t WITH (FORCESEEK) ON t.A = h.B")]
    [InlineData("SELECT t.C FROM dbo.H h JOIN dbo.T t WITH (FORCESEEK) ON t.A = h.B AND t.C = h.C")]
    [InlineData("SELECT C FROM dbo.T WITH (INDEX(IX_B, IX_C)) WHERE B = 5 AND C = 5")]
    [InlineData("SELECT A FROM dbo.T WITH (INDEX(IX_B, IX_C))")]
    [InlineData("SELECT B, C FROM dbo.T WITH (INDEX(IX_B, IX_C))")]
    [InlineData("SELECT t.C FROM dbo.T t WITH (FORCESEEK) LEFT JOIN dbo.H h ON h.B = t.A")]
    [InlineData("SELECT h.B, t.C FROM dbo.H h LEFT JOIN dbo.T t WITH (FORCESEEK) ON t.A = h.B")]
    [InlineData("SELECT A FROM dbo.T WITH (INDEX(IX_Filtered))")]
    [InlineData("SELECT A FROM dbo.T WITH (NOEXPAND)")]
    [InlineData("SELECT A FROM dbo.PlainView WITH (NOEXPAND)")]
    [InlineData("SELECT A FROM dbo.IndexedView WITH (NOEXPAND)")]
    [InlineData("SELECT A FROM dbo.PlainView WITH (FORCESEEK(IX_B(B))) WHERE B = 5")]
    public async Task HintOutcome_MatchesSqlServer2025(string query)
    {
        var sql = query + " OPTION (MAXDOP 1);";
        var server = await ServerOutcomeAsync(database.ConnectionString, sql);
        var ours = OurOutcome(sql, database.Catalog);

        Assert.True(server == ours, $"{query}\n  server {server}\n  optimizer {ours}");
    }

    private static string OurOutcome(string sql, DatabaseCatalog catalog)
    {
        var script = (TSqlScript)SqlScriptParser.ParseText("query", sql).Fragment!;
        var result = CascadesEngine.Optimize(
            script.Batches[0].Statements.OfType<SelectStatement>().Single(),
            catalog,
            CardinalityModelOptions.New(catalog.CompatibilityLevel ?? 170),
            CostModelContext.From(catalog, statementMaxDop: 1));
        if (result.ErrorNumber is { } number)
        {
            return $"Msg {number}";
        }

        return result.Plan is { } plan ? string.Join(", ", Leaves(plan).Order(StringComparer.Ordinal)) : "no plan";
    }

    private static IEnumerable<string> Leaves(PhysicalPlanNode node)
    {
        var access = node.Kind switch
        {
            PhysicalOperatorKind.TableScan => "Table Scan",
            PhysicalOperatorKind.ClusteredIndexScan => "Clustered Index Scan",
            PhysicalOperatorKind.ClusteredIndexSeek => "Clustered Index Seek",
            PhysicalOperatorKind.IndexScan => "Index Scan",
            PhysicalOperatorKind.IndexSeek => "Index Seek",
            _ => null,
        };
        return access is null
            ? node.Children.SelectMany(Leaves)
            : [$"{access} {node.Details.Index?.Name}".TrimEnd()];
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
                Scan: relOp.Elements().FirstOrDefault(element => element.Name.LocalName is "IndexScan" or "TableScan")))
            .Where(static entry => entry.Scan is not null && entry.Scan.Attribute("Lookup")?.Value is not ("1" or "true"))
            .Select(static entry =>
            {
                var index = entry.Scan!.Element(Plan + "Object")?.Attribute("Index")?.Value.Trim('[', ']');
                var name = entry.Operator.Replace("Columnstore Index Scan", "Clustered Index Scan", StringComparison.Ordinal);
                return $"{name} {(name == "Table Scan" ? null : index)}".TrimEnd();
            });
        return string.Join(", ", accesses.Order(StringComparer.Ordinal));
    }
}
