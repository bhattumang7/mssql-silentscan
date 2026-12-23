using System.Xml.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Parsing;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;
using static SilentScan.Tests.Integration.ShowplanCostOracle;

namespace SilentScan.Tests.Integration;

public sealed class NestedAggregateSkewDatabase : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    public string Name { get; } = $"{nameof(NestedAggregateSkewOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(Name);
        await new DatabaseProvisioner(Options).SetCompatibilityLevelAsync(Name, 170);
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.A (Id INT NOT NULL, K INT NOT NULL);
            CREATE TABLE dbo.B (Id INT NOT NULL, K INT NOT NULL);
            CREATE TABLE dbo.C (Id INT NOT NULL, K INT NOT NULL);
            CREATE TABLE dbo.D (Id INT NOT NULL, K INT NOT NULL);
            CREATE TABLE dbo.Big (Id INT NOT NULL, G INT NOT NULL, V INT NOT NULL, M DECIMAL(18,4) NOT NULL);
            CREATE TABLE dbo.S1 (Id INT NOT NULL, K INT NOT NULL);
            CREATE TABLE dbo.S2 (Id INT NOT NULL, K INT NOT NULL);
            CREATE TABLE dbo.Names (Id INT NOT NULL, Name VARCHAR(50) NOT NULL, Code NVARCHAR(40) NOT NULL);
            CREATE TABLE dbo.Tags (Id INT NOT NULL, Name VARCHAR(50) NOT NULL);
            CREATE TABLE dbo.Pairs (Name VARCHAR(50) NOT NULL, Code VARCHAR(40) NOT NULL);
            CREATE TABLE dbo.Codes (Id INT NOT NULL, Code VARCHAR(40) NOT NULL);
            GO
            WITH N AS (SELECT TOP (200000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects a CROSS JOIN sys.all_objects b) INSERT dbo.Names(Id, Name, Code) SELECT n, CONCAT('name-', n % 500), CONCAT(N'code-', n % 50) FROM N;
            WITH N AS (SELECT TOP (500) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects) INSERT dbo.Tags(Id, Name) SELECT n, CONCAT('name-', n % 500) FROM N;
            WITH N AS (SELECT TOP (200000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects a CROSS JOIN sys.all_objects b) INSERT dbo.Pairs(Name, Code) SELECT CONCAT('name-', n % 500), CONCAT('code-', n % 50) FROM N;
            WITH N AS (SELECT TOP (50) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects) INSERT dbo.Codes(Id, Code) SELECT n, CONCAT('code-', n % 50) FROM N;
            WITH N AS (SELECT TOP (10) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects) INSERT dbo.A(Id, K) SELECT n, n FROM N;
            WITH N AS (SELECT TOP (40) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects) INSERT dbo.B(Id, K) SELECT n, n % 20 FROM N;
            WITH N AS (SELECT TOP (60) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects) INSERT dbo.C(Id, K) SELECT n, n % 20 FROM N;
            WITH N AS (SELECT TOP (30) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects) INSERT dbo.D(Id, K) SELECT n, n % 20 FROM N;
            WITH N AS (SELECT TOP (200000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects a CROSS JOIN sys.all_objects b) INSERT dbo.Big(Id, G, V, M) SELECT n, n % 100, n, n FROM N;
            WITH N AS (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects a CROSS JOIN sys.all_objects b) INSERT dbo.S1(Id, K) SELECT n, CASE WHEN n <= 3000 THEN 1 ELSE n END FROM N;
            WITH N AS (SELECT TOP (8000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects a CROSS JOIN sys.all_objects b) INSERT dbo.S2(Id, K) SELECT n, CASE WHEN n <= 500 THEN 1 ELSE n + 2000 END FROM N;
            GO
            CREATE STATISTICS st_A_K ON dbo.A (K) WITH FULLSCAN;
            CREATE STATISTICS st_B_K ON dbo.B (K) WITH FULLSCAN;
            CREATE STATISTICS st_C_K ON dbo.C (K) WITH FULLSCAN;
            CREATE STATISTICS st_D_K ON dbo.D (K) WITH FULLSCAN;
            CREATE STATISTICS st_Big_G ON dbo.Big (G) WITH FULLSCAN;
            CREATE STATISTICS st_S1_K ON dbo.S1 (K) WITH FULLSCAN;
            CREATE STATISTICS st_S2_K ON dbo.S2 (K) WITH FULLSCAN;
            CREATE STATISTICS st_Names_Name ON dbo.Names (Name) WITH FULLSCAN;
            CREATE STATISTICS st_Names_Code ON dbo.Names (Code) WITH FULLSCAN;
            CREATE STATISTICS st_Tags_Name ON dbo.Tags (Name) WITH FULLSCAN;
            CREATE STATISTICS st_Pairs_Name ON dbo.Pairs (Name) WITH FULLSCAN;
            CREATE STATISTICS st_Pairs_Code ON dbo.Pairs (Code) WITH FULLSCAN;
            CREATE STATISTICS st_A_Id ON dbo.A (Id) WITH FULLSCAN;
            CREATE STATISTICS st_B_Id ON dbo.B (Id) WITH FULLSCAN;
            CREATE STATISTICS st_C_Id ON dbo.C (Id) WITH FULLSCAN;
            CREATE STATISTICS st_D_Id ON dbo.D (Id) WITH FULLSCAN;
            CREATE STATISTICS st_Big_Id ON dbo.Big (Id) WITH FULLSCAN;
            CREATE STATISTICS st_Big_V ON dbo.Big (V) WITH FULLSCAN;
            CREATE STATISTICS st_Big_M ON dbo.Big (M) WITH FULLSCAN;
            CREATE STATISTICS st_S1_Id ON dbo.S1 (Id) WITH FULLSCAN;
            CREATE STATISTICS st_S2_Id ON dbo.S2 (Id) WITH FULLSCAN;
            CREATE STATISTICS st_Names_Id ON dbo.Names (Id) WITH FULLSCAN;
            CREATE STATISTICS st_Tags_Id ON dbo.Tags (Id) WITH FULLSCAN;
            CREATE STATISTICS st_Codes_Code ON dbo.Codes (Code) WITH FULLSCAN;
            CREATE STATISTICS st_Codes_Id ON dbo.Codes (Id) WITH FULLSCAN;
            """,
            Name);
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(Name);
}

[Trait("Category", "Oracle")]
public sealed class NestedAggregateSkewOracleTests(NestedAggregateSkewDatabase database) : IClassFixture<NestedAggregateSkewDatabase>
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private const string Loop = "OPTION (LOOP JOIN, FORCE ORDER, MAXDOP 1, NO_PERFORMANCE_SPOOL)";

    private const string Parallel = "OPTION (MAXDOP 4, HASH GROUP, USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE'))";

    private const string Legacy = "USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION')";

    private const string SingleAggregate = "single aggregate";

    public static TheoryData<string, string> SingleAggregateQueries
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var function in new[] { "SUM", "AVG", "COUNT", "VAR", "MIN" })
            {
                foreach (var column in new[] { "V", "M" })
                {
                    var select = $"SELECT G, {function}({column}) AS R FROM dbo.Big GROUP BY G";
                    data.Add($"{SingleAggregate} {function} {column} serial", $"{select} OPTION (HASH GROUP, MAXDOP 1)");
                    data.Add($"{SingleAggregate} {function} {column} parallel", $"{select} {Parallel}");
                }
            }

            return data;
        }
    }

    public static TheoryData<string, string> Queries => new()
    {
        { "loops three deep", $"SELECT a.Id, d.Id FROM dbo.A a INNER JOIN (dbo.B b INNER JOIN (dbo.C c INNER JOIN dbo.D d ON c.K = d.K) ON b.K = c.K) ON a.K = b.K {Loop}" },
        { "outer loops three deep", $"SELECT a.Id, d.Id FROM dbo.A a LEFT JOIN (dbo.B b LEFT JOIN (dbo.C c LEFT JOIN dbo.D d ON c.K = d.K) ON b.K = c.K) ON a.K = b.K {Loop}" },
        { "partial aggregate count", $"SELECT G, COUNT(*) AS C FROM dbo.Big GROUP BY G {Parallel}" },
        { "partial aggregate sum", $"SELECT G, SUM(V) AS S FROM dbo.Big GROUP BY G {Parallel}" },
        { "partial aggregate without aggregates", $"SELECT G FROM dbo.Big GROUP BY G {Parallel}" },
        { "skewed merge join", "SELECT a.Id, b.Id FROM dbo.S1 a INNER JOIN dbo.S2 b ON a.K = b.K OPTION (MERGE JOIN, MAXDOP 1)" },
        { "skewed merge join legacy", $"SELECT a.Id, b.Id FROM dbo.S1 a INNER JOIN dbo.S2 b ON a.K = b.K OPTION (MERGE JOIN, MAXDOP 1, {Legacy})" },
        { "skewed hash join", "SELECT a.Id, b.Id FROM dbo.S1 a INNER JOIN dbo.S2 b ON a.K = b.K OPTION (HASH JOIN, MAXDOP 1)" },
        { "skewed hash join legacy", $"SELECT a.Id, b.Id FROM dbo.S1 a INNER JOIN dbo.S2 b ON a.K = b.K OPTION (HASH JOIN, MAXDOP 1, {Legacy})" },
        { "parallel hash join with bitmap", $"SELECT t.Id, b.V FROM dbo.Tags t INNER JOIN dbo.Names n ON t.Name = n.Name INNER JOIN dbo.Big b ON b.Id = n.Id WHERE t.Id <= 20 {Parallel}" },
        { "exchange on a varchar key", $"SELECT t.Id, n.Id FROM dbo.Tags t INNER JOIN dbo.Names n ON t.Name = n.Name {Parallel}" },
        { "exchange on two varchar group keys", $"SELECT Name, Code, COUNT(*) AS C FROM dbo.Pairs GROUP BY Name, Code {Parallel}" },
        { "hash aggregate count", "SELECT Name, COUNT(*) AS C FROM dbo.Names GROUP BY Name OPTION (HASH GROUP, MAXDOP 1)" },
        { "hash aggregate sum avg min", "SELECT G, SUM(V) AS S, AVG(V) AS A, MIN(V) AS M FROM dbo.Big GROUP BY G OPTION (HASH GROUP, MAXDOP 1)" },
        { "partial aggregate several states", $"SELECT G, SUM(V) AS S, AVG(V) AS A, MAX(V) AS M FROM dbo.Big GROUP BY G {Parallel}" },
        { "partial aggregate with many groups", $"SELECT Id, COUNT(*) AS C FROM dbo.Big GROUP BY Id {Parallel}" },
        { "batch parallel sum", "SELECT G, SUM(V) AS S FROM dbo.Big GROUP BY G OPTION (MAXDOP 4, HASH GROUP, USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE'))" },
        { "batch parallel avg decimal", "SELECT G, AVG(M) AS A FROM dbo.Big GROUP BY G OPTION (MAXDOP 4, HASH GROUP, USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE'))" },
        { "row parallel sum", "SELECT G, SUM(V) AS S FROM dbo.Big GROUP BY G OPTION (MAXDOP 4, HASH GROUP, USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE', 'DISALLOW_BATCH_MODE'))" },
        { "row parallel sum decimal", "SELECT G, SUM(M) AS S FROM dbo.Big GROUP BY G OPTION (MAXDOP 4, HASH GROUP, USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE', 'DISALLOW_BATCH_MODE'))" },
        { "row parallel avg decimal", "SELECT G, AVG(M) AS A FROM dbo.Big GROUP BY G OPTION (MAXDOP 4, HASH GROUP, USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE', 'DISALLOW_BATCH_MODE'))" },
        { "row parallel count", "SELECT G, COUNT(*) AS C FROM dbo.Big GROUP BY G OPTION (MAXDOP 4, HASH GROUP, USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE', 'DISALLOW_BATCH_MODE'))" },
        { "row parallel sum avg max", "SELECT G, SUM(V) AS S, AVG(V) AS A, MAX(V) AS X FROM dbo.Big GROUP BY G OPTION (MAXDOP 4, HASH GROUP, USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE', 'DISALLOW_BATCH_MODE'))" },
    };

    public static TheoryData<string, string> BitmapQueries => new()
    {
        { "bitmap H1", $"SELECT t.Id, b.V FROM dbo.Tags t INNER JOIN dbo.Names n ON t.Name = n.Name INNER JOIN dbo.Big b ON b.Id = n.Id WHERE t.Id <= 1 {Parallel}" },
        { "bitmap H100", $"SELECT t.Id, b.V FROM dbo.Tags t INNER JOIN dbo.Names n ON t.Name = n.Name INNER JOIN dbo.Big b ON b.Id = n.Id WHERE t.Id <= 100 {Parallel}" },
        { "bitmap H250", $"SELECT t.Id, b.V FROM dbo.Tags t INNER JOIN dbo.Names n ON t.Name = n.Name INNER JOIN dbo.Big b ON b.Id = n.Id WHERE t.Id <= 250 {Parallel}" },
        { "bitmap H400", $"SELECT t.Id, b.V FROM dbo.Tags t INNER JOIN dbo.Names n ON t.Name = n.Name INNER JOIN dbo.Big b ON b.Id = n.Id WHERE t.Id <= 400 {Parallel}" },
        { "bitmap H500", $"SELECT t.Id, b.V FROM dbo.Tags t INNER JOIN dbo.Names n ON t.Name = n.Name INNER JOIN dbo.Big b ON b.Id = n.Id WHERE t.Id <= 500 {Parallel}" },
        { "bitmap H20s", "SELECT t.Id, b.V FROM dbo.Tags t INNER JOIN dbo.Names n ON t.Name = n.Name INNER JOIN dbo.Big b ON b.Id = n.Id WHERE t.Id <= 20 OPTION (HASH JOIN, FORCE ORDER, MAXDOP 1)" },
        { "bitmap H20b", "SELECT t.Id, b.V FROM dbo.Tags t INNER JOIN dbo.Names n ON t.Name = n.Name INNER JOIN dbo.Big b ON b.Id = n.Id WHERE t.Id <= 20 OPTION (HASH JOIN, MAXDOP 1)" },
        { "bitmap Ms", "SELECT a.Id, b.V FROM dbo.S1 a INNER JOIN dbo.Big b ON a.K = b.Id OPTION (MERGE JOIN, MAXDOP 1)" },
        { "bitmap star serial X1", "SELECT t.Id, b.V FROM dbo.Tags t INNER JOIN dbo.Names n ON t.Name = n.Name INNER JOIN dbo.Big b ON b.Id = n.Id WHERE t.Id <= 20 OPTION (MAXDOP 1, USE HINT('DISALLOW_BATCH_MODE'))" },
    };

    [Theory]
    [MemberData(nameof(BitmapQueries))]
    public Task BitmapPlan_MatchesShowplan(string label, string sql) => Plan_MatchesShowplan(label, sql);

    public static TheoryData<string, string> RowModeBitmapQueries => new()
    {
        { "parallel merge join", "SELECT a.Id, b.V FROM dbo.S1 a INNER JOIN dbo.Big b ON a.K = b.Id OPTION (MERGE JOIN, MAXDOP 4, USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE'))" },
        { "bitmap H20r", "SELECT t.Id, b.V FROM dbo.Tags t INNER JOIN dbo.Names n ON t.Name = n.Name INNER JOIN dbo.Big b ON b.Id = n.Id WHERE t.Id <= 20 OPTION (MAXDOP 4, USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE', 'DISALLOW_BATCH_MODE'))" },
        { "bitmap star two dimensions X3", "SELECT t.Id, c.Id FROM dbo.Tags t INNER JOIN dbo.Pairs p ON t.Name = p.Name INNER JOIN dbo.Codes c ON c.Code = p.Code WHERE t.Id <= 20 AND c.Id <= 5 OPTION (MAXDOP 4, USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE', 'DISALLOW_BATCH_MODE'))" },
        { "bitmap star filtered fact P9", "SELECT t.Id, b.V FROM dbo.Tags t INNER JOIN dbo.Names n ON t.Name = n.Name INNER JOIN dbo.Big b ON b.Id = n.Id WHERE t.Id <= 20 AND n.Id <= 190000 OPTION (MAXDOP 4, USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE', 'DISALLOW_BATCH_MODE'))" },
        { "bitmap Mw", "SELECT a.Id, b.V FROM dbo.S1 a INNER JOIN dbo.Big b ON a.K = b.Id WHERE a.Id <= 100 OPTION (MERGE JOIN, MAXDOP 4, USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE'))" },
    };

    [Theory]
    [MemberData(nameof(RowModeBitmapQueries))]
    public Task RowModePlan_MatchesShowplanWithoutTheFreeBitmapOperatorThatAPassAfterOptimizationAdds(string label, string sql) =>
        ComparePlanAsync(label, sql, static op => op.Attribute("PhysicalOp")!.Value is not ("Compute Scalar" or "Bitmap"));

    [Theory]
    [MemberData(nameof(Queries))]
    [MemberData(nameof(SingleAggregateQueries))]
    public Task Plan_MatchesShowplan(string label, string sql) =>
        ComparePlanAsync(label, sql, static op => op.Attribute("PhysicalOp")!.Value != "Compute Scalar");

    private async Task ComparePlanAsync(string label, string sql, Func<XElement, bool> compared)
    {
        var cs = Options.BuildConnectionString(database.Name);
        var catalog = await new LiveCatalogReader(cs).ReadAsync();
        var parsed = SqlScriptParser.ParseText("oracle.sql", sql);
        Assert.False(parsed.HasErrors);
        var select = Assert.IsType<SelectStatement>(((TSqlScript)parsed.Fragment!).Batches[0].Statements[0]);
        var result = CascadesEngine.Optimize(select, catalog, sql.Contains(Legacy, StringComparison.Ordinal) ? CardinalityModelOptions.Legacy(170) : CardinalityModelOptions.New(170), CostModelContext.From(catalog, statementMaxDop: sql.Contains("MAXDOP 4", StringComparison.Ordinal) ? 4 : 1));
        Assert.True(result.Plan is not null, $"{label}: no plan, {result.UnmodeledReason}");

        var plan = await GetPlanAsync(cs, sql);
        var server = plan.Descendants(Ns + "RelOp").Where(compared).ToList();
        var nodes = new List<PhysicalPlanNode>();
        Flatten(result.Plan!, nodes);

        var mismatches = new List<string>();
        if (server.Count > 0 && (string?)server[0].Attribute("LogicalOp") == "Gather Streams" && nodes[0].Kind != PhysicalOperatorKind.ParallelExchange)
        {
            mismatches.Add($"{label}: the server gathers streams on top, SilentScan has no exchange there");
            server.RemoveAt(0);
        }

        Assert.True(
            server.Select(ServerShape).SequenceEqual(nodes.Select(NodeShape)),
            $"{string.Concat(mismatches)} {label}: server {string.Join(",", server.Select(ServerShape))} vs SilentScan {string.Join(",", nodes.Select(NodeShape))}");

        for (var i = 0; i < nodes.Count; i++)
        {
            var name = $"{label} node {i} {NodeShape(nodes[i])} (server {ServerShape(server[i])}) [{nodes[i].Description}; lines={nodes[i].Cost.Lines is not null} rewinds={nodes[i].EstimatedRewinds:F2} rebinds={nodes[i].EstimatedRebinds:F2}]";
            Check(mismatches, name + " rows", nodes[i].EstimatedRows, D(server[i], "EstimateRows"));
            Check(mismatches, name + " subtree", nodes[i].Cost.SubtreeCost, D(server[i], "EstimatedTotalSubtreeCost"));
            if (label.StartsWith(SingleAggregate, StringComparison.Ordinal))
            {
                Check(mismatches, name + " row size", nodes[i].AverageRowBytes, D(server[i], "AvgRowSize"));
            }
        }

        Assert.True(mismatches.Count == 0, string.Join("\n", mismatches));
    }

    private static string ServerShape(XElement op) =>
        Normalize(op.Attribute("PhysicalOp")!.Value)
        + (op.Attribute("LogicalOp")!.Value == "Partial Aggregate" ? ":partial" : string.Empty)
        + string.Concat(op.Elements().Elements(Ns + "Object").Select(o => ":" + o.Attribute("Table")!.Value.Trim('[', ']')));

    private static string NodeShape(PhysicalPlanNode node) =>
        Normalize(node.Kind.ToString())
        + (node.Description.Contains("Partial Aggregate", StringComparison.Ordinal) ? ":partial" : string.Empty)
        + (node.Metadata?.Table is { } table ? ":" + table.Name : string.Empty);

    private static string Normalize(string name) =>
        name.Replace(" ", "", StringComparison.Ordinal)
            .Replace("ParallelExchange", "Parallelism", StringComparison.Ordinal)
            .Replace("NestedLoopsJoin", "NestedLoops", StringComparison.Ordinal)
            .Replace("MergeJoin", "Merge", StringComparison.Ordinal)
            .Replace("HashJoin", "Hash", StringComparison.Ordinal)
            .Replace("HashAggregate", "Hash", StringComparison.Ordinal)
            .Replace("HashMatch", "Hash", StringComparison.Ordinal);

    private static void Check(List<string> mismatches, string label, double actual, double expected)
    {
        if (Math.Abs(actual - expected) > Math.Max(1e-6, expected * 1e-4))
        {
            mismatches.Add($"{label}: SilentScan={actual:F7}, SQLServer={expected:F7}");
        }
    }

    private static void Flatten(PhysicalPlanNode node, List<PhysicalPlanNode> into)
    {
        into.Add(node);
        foreach (var child in node.Children)
        {
            Flatten(child, into);
        }
    }
}
