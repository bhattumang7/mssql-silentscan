using System.Globalization;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Catalog;
using SilentScan.Core.Optimizer.Algebrizer;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Optimizer.Engine.Cardinality;
using SilentScan.Core.Optimizer.Engine.Rules;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Core.Parsing;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

public sealed class IndexStrategyDriverDatabase : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private readonly string _databaseName = $"{nameof(IndexStrategyDriverOracleTests)}_{Guid.NewGuid():N}";

    private DatabaseCatalog? _catalog;

    public string ConnectionString => Options.BuildConnectionString(_databaseName);

    public DatabaseCatalog Catalog => _catalog ?? throw new InvalidOperationException("The database is not set up.");

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.T (
                A INT NOT NULL PRIMARY KEY CLUSTERED,
                B INT NULL,
                C INT NOT NULL,
                D INT NOT NULL,
                E INT NOT NULL,
                F INT NOT NULL,
                S VARCHAR(20) NOT NULL,
                Pad CHAR(200) NOT NULL
            );
            CREATE TABLE dbo.H (
                B INT NOT NULL,
                C INT NOT NULL,
                N INT NULL,
                Pad CHAR(200) NOT NULL
            );
            GO
            WITH N AS (
                SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT INTO dbo.T (A, B, C, D, E, F, S, Pad)
            SELECT n, n % 1000, n % 100, n % 37, n % 2000, n, CONCAT(CHAR(97 + n % 26), CHAR(97 + (n / 26) % 26), n), 'x'
            FROM N;
            GO
            INSERT INTO dbo.H (B, C, N, Pad)
            SELECT F % 1000, C, CASE WHEN F % 10 = 0 THEN NULL ELSE F % 1000 END, 'x' FROM dbo.T;
            GO
            CREATE NONCLUSTERED INDEX IX_B ON dbo.T (B);
            CREATE NONCLUSTERED INDEX IX_CD ON dbo.T (C, D);
            CREATE NONCLUSTERED INDEX IX_E ON dbo.T (E) INCLUDE (F);
            CREATE NONCLUSTERED INDEX IX_F ON dbo.T (F DESC);
            CREATE NONCLUSTERED INDEX IX_S ON dbo.T (S);
            CREATE NONCLUSTERED INDEX IX_HB ON dbo.H (B);
            GO
            UPDATE STATISTICS dbo.T WITH FULLSCAN;
            CREATE STATISTICS ST_HN ON dbo.H (N) WITH FULLSCAN;
            UPDATE STATISTICS dbo.H WITH FULLSCAN;
            """,
            _databaseName);
        _catalog = await new LiveCatalogReader(ConnectionString).ReadAsync();
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);
}

[Trait("Category", "Oracle")]
public sealed class IndexStrategyDriverOracleTests(IndexStrategyDriverDatabase database) : IClassFixture<IndexStrategyDriverDatabase>
{
    private const double Tolerance = 0.001;

    private static readonly XNamespace Plan = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    private sealed record Shape(string Operator, string Seek, string Residual, double Rows, double Cost);

    public static TheoryData<string> DriverQueries =>
    [
        "SELECT A FROM dbo.T WHERE B = 5",
        "SELECT A FROM dbo.T WHERE B > 990",
        "SELECT A FROM dbo.T WHERE B BETWEEN 10 AND 12",
        "SELECT A FROM dbo.T WHERE B IN (5, 6)",
        "SELECT A FROM dbo.T WHERE C = 3 AND D = 4",
        "SELECT A FROM dbo.T WHERE B <> 5",
        "SELECT A FROM dbo.T WHERE B NOT IN (5, 6)",
        "SELECT A FROM dbo.T WHERE B > 5 AND B > 7",
        "SELECT A FROM dbo.T WHERE B > 5 AND B IS NOT NULL",
        "SELECT E, F FROM dbo.T WHERE E = 7",
        "SELECT Pad FROM dbo.T WHERE E = 7",
        "SELECT B FROM dbo.H WHERE B = 5",
        "SELECT C FROM dbo.H WHERE B = 5",
        "SELECT A FROM dbo.T WHERE F > 19990",
    ];

    public static TheoryData<string> OptimizerQueries =>
    [
        "SELECT A FROM dbo.T WHERE B = 5",
        "SELECT A FROM dbo.T WHERE B > 990",
        "SELECT A FROM dbo.T WHERE B BETWEEN 10 AND 12",
        "SELECT A FROM dbo.T WHERE B IN (5, 6)",
        "SELECT A FROM dbo.T WHERE C = 3 AND D = 4",
        "SELECT A FROM dbo.T WHERE B <> 5",
        "SELECT A FROM dbo.T WHERE B NOT IN (5, 6)",
        "SELECT A FROM dbo.T WHERE B > 5 AND B > 7",
        "SELECT A FROM dbo.T WHERE B > 5 AND B IS NOT NULL",
        "SELECT E, F FROM dbo.T WHERE E = 7",
        "SELECT Pad FROM dbo.T WHERE E = 7",
        "SELECT B FROM dbo.H WHERE B = 5",
        "SELECT C FROM dbo.H WHERE B = 5",
        "SELECT A FROM dbo.T WHERE F > 19990",
        "SELECT Pad FROM dbo.T WHERE B > 5",
        "SELECT C FROM dbo.H WHERE N NOT IN (5, 6)",
        "SELECT A FROM dbo.T WHERE B = 5 AND E = 7",
        "SELECT A, B FROM dbo.T WHERE B > 990 ORDER BY B",
        "SELECT A, B FROM dbo.T WHERE B > 990 ORDER BY A",
    ];

    [Theory]
    [MemberData(nameof(DriverQueries))]
    public Task DriverPlan_MatchesSqlServer2025Showplan(string query) => AssertSamePlanAsync(query);

    [Fact(Skip = "The engine's index union, which plans each OR arm through the index strategy and groups the locators, is not ported: the server costs 0.0122905 with a Stream Aggregate, the tool 0.018188 with a Sort")]
    public Task OptimizerPlanForAnIndexUnion_MatchesSqlServer2025Showplan() =>
        AssertOptimizerPlanAsync("SELECT A FROM dbo.T WHERE B = 5 OR E = 7");

    [Theory]
    [MemberData(nameof(OptimizerQueries))]
    public Task OptimizerPlan_MatchesSqlServer2025Showplan(string query) => AssertOptimizerPlanAsync(query);

    private async Task AssertOptimizerPlanAsync(string query)
    {
        var sql = query + " OPTION (MAXDOP 1);";
        var server = await ServerShapeAsync(database.ConnectionString, sql);
        var ours = OptimizerShape(sql, database.Catalog);
        Assert.True(
            ours is not null && Matches(ours, server),
            $"{query}\n  server {server}\n  optimizer {ours?.ToString() ?? "no plan"}");
    }

    private static Shape? OptimizerShape(string sql, DatabaseCatalog catalog)
    {
        var script = (TSqlScript)SqlScriptParser.ParseText("query", sql).Fragment!;
        var bound = SqlAlgebrizer.Bind((SelectStatement)script.Batches[0].Statements[0], catalog);
        var root = QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog);
        var result = CascadesEngine.OptimizeRelOp(
            root,
            bound.ColRefs,
            CardinalityModelOptions.New(catalog.CompatibilityLevel ?? 170),
            CostModelContext.From(catalog, statementMaxDop: 1),
            hints: bound.QueryHints,
            catalog: catalog);
        return result.Plan is { } plan ? Describe(plan) : null;
    }

    [Fact(Skip = "The estimate of a LIKE with a literal prefix needs the string summary, which is not modelled.")]
    public Task DriverPlanForALikePrefix_MatchesSqlServer2025Showplan() =>
        AssertSamePlanAsync("SELECT A FROM dbo.T WHERE S LIKE 'ab%'");

    private async Task AssertSamePlanAsync(string query)
    {
        var sql = query + " OPTION (MAXDOP 1);";
        var server = await ServerShapeAsync(database.ConnectionString, sql);
        var (ours, unsupported) = TryDriverShape(sql, database.Catalog);
        Assert.True(
            ours is not null && Matches(ours, server),
            $"{query}\n  server {server}\n  driver {ours?.ToString() ?? "no plan"} {unsupported}");
    }

    private static bool Matches(Shape ours, Shape server) =>
        ours.Operator == server.Operator
        && ours.Seek == server.Seek
        && ours.Residual == server.Residual
        && Close(ours.Rows, server.Rows)
        && Close(ours.Cost, server.Cost);

    private static bool Close(double ours, double server) =>
        Math.Abs(ours - server) <= Tolerance * Math.Max(Math.Abs(server), 1e-6);

    private static (Shape? Shape, string? Unsupported) TryDriverShape(string sql, DatabaseCatalog catalog)
    {
        try
        {
            return DriverShape(sql, catalog);
        }
        catch (UnmodeledEstimateException exception)
        {
            return (null, exception.Message);
        }
    }

    private static (Shape? Shape, string? Unsupported) DriverShape(string sql, DatabaseCatalog catalog)
    {
        var script = (TSqlScript)SqlScriptParser.ParseText("query", sql).Fragment!;
        var bound = SqlAlgebrizer.Bind((SelectStatement)script.Batches[0].Statements[0], catalog);
        var root = QueryNormalizer.Normalize(bound.Root, bound.ColRefs, catalog);
        var options = CardinalityModelOptions.New(catalog.CompatibilityLevel ?? 170);
        var memo = new EngineMemo(bound.ColRefs, catalog);
        var groupId = memo.InsertRelOp(FindSelect(root), options);
        var context = new EngineRuleContext(
            memo,
            groupId,
            EngineStages.Search1,
            new SearchSettings(options, CostModelContext.From(catalog, statementMaxDop: 1)),
            new RequiredProperties(EquatableList<ColRefSortKey>.Empty, false),
            new SearchSwitches(true, true, false, true, true, true),
            (_, _) => null);
        var result = SelectToIndexSeekRule.BuildPlans(memo.GetGroup(groupId).Expressions[0], context);
        if (result is null)
        {
            return (null, "shape not supported");
        }

        var cheapest = result.Solutions
            .Select(static solution => solution.Plan!)
            .OrderBy(static plan => plan.Cost.SubtreeCost)
            .FirstOrDefault();
        return (cheapest is null ? null : Describe(cheapest), result.Unsupported);
    }

    private static RelSelect FindSelect(RelOp op) =>
        op switch
        {
            RelSelect select => select,
            RelProject project => FindSelect(project.Child),
            _ => throw new InvalidOperationException($"No filter under {op.GetType().Name}."),
        };

    private static Shape Describe(PhysicalPlanNode plan)
    {
        var nodes = Flatten(plan).ToList();
        var seeks = nodes.Where(static node => node.Details.IsSeek).Select(static node => node.Details.SeekPredicate).OfType<IFilterPredicate>();
        var seek = Columns(plan.Kind == PhysicalOperatorKind.NestedLoopsJoin ? seeks.Take(1) : seeks);
        var residual = Columns(nodes
            .SelectMany(static node => new[] { node.Details.Predicate, node.Details.ResidualPredicate })
            .OfType<IFilterPredicate>());
        return new Shape(Name(plan.Kind), seek, residual, plan.EstimatedRows, plan.Cost.SubtreeCost);
    }

    private static IEnumerable<PhysicalPlanNode> Flatten(PhysicalPlanNode node) =>
        new[] { node }.Concat(node.Children.SelectMany(Flatten));

    private static string Name(PhysicalOperatorKind kind) =>
        kind switch
        {
            PhysicalOperatorKind.IndexSeek => "Index Seek",
            PhysicalOperatorKind.ClusteredIndexSeek => "Clustered Index Seek",
            PhysicalOperatorKind.IndexScan => "Index Scan",
            PhysicalOperatorKind.ClusteredIndexScan => "Clustered Index Scan",
            PhysicalOperatorKind.TableScan => "Table Scan",
            PhysicalOperatorKind.NestedLoopsJoin => "Nested Loops",
            PhysicalOperatorKind.HashJoin => "Hash Match",
            PhysicalOperatorKind.MergeJoin => "Merge Join",
            _ => kind.ToString(),
        };

    private static string Columns(IFilterPredicate? predicate) =>
        predicate is null ? string.Empty : Columns([predicate]);

    private static string Columns(IEnumerable<IFilterPredicate> predicates) =>
        Join(predicates.SelectMany(Names));

    private static string Join(IEnumerable<string> names) =>
        string.Join(',', names.Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase));

    private static IEnumerable<string> Names(IFilterPredicate predicate) =>
        predicate switch
        {
            ColumnComparisonPredicate comparison => [comparison.ColumnName],
            ColumnBetweenPredicate between => [between.ColumnName],
            ColumnInListPredicate list => [list.ColumnName],
            ColumnNullPredicate test => [test.ColumnName],
            ColumnLikePredicate like => [like.ColumnName],
            ColumnToColumnPredicate pair => [pair.LeftColumn, pair.RightColumn],
            AndFilterPredicate and => and.Children.SelectMany(Names),
            OrFilterPredicate or => or.Children.SelectMany(Names),
            _ => ["?"],
        };

    private static async Task<Shape> ServerShapeAsync(string connectionString, string sql)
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
        var document = XDocument.Parse((string)(await command.ExecuteScalarAsync())!);
        var root = document.Descendants(Plan + "QueryPlan").First().Elements(Plan + "RelOp").First();
        var seek = Join(root.DescendantsAndSelf(Plan + "SeekPredicates")
            .Descendants(Plan + "RangeColumns")
            .Elements(Plan + "ColumnReference")
            .Select(static column => column.Attribute("Column")!.Value));
        if (root.Attribute("PhysicalOp")!.Value == "Nested Loops")
        {
            seek = Join(root.Descendants(Plan + "SeekPredicates")
                .First()
                .Descendants(Plan + "RangeColumns")
                .Elements(Plan + "ColumnReference")
                .Select(static column => column.Attribute("Column")!.Value));
        }

        var residual = Join(root.DescendantsAndSelf(Plan + "Predicate")
            .Descendants(Plan + "ColumnReference")
            .Select(static column => column.Attribute("Column")!.Value));
        return new Shape(
            root.Attribute("PhysicalOp")!.Value,
            seek,
            residual,
            double.Parse(root.Attribute("EstimateRows")!.Value, CultureInfo.InvariantCulture),
            double.Parse(root.Attribute("EstimatedTotalSubtreeCost")!.Value, CultureInfo.InvariantCulture));
    }
}
