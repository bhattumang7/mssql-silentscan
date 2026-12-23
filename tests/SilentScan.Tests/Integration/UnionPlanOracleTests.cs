using System.Globalization;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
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

public sealed class UnionPlanDatabase : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    public string Name { get; } = $"{nameof(UnionPlanOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(Name);
        await new DatabaseProvisioner(Options).SetCompatibilityLevelAsync(Name, 170);
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.A (x INT NOT NULL, y INT NOT NULL, z INT NOT NULL);
            CREATE TABLE dbo.B (x INT NOT NULL, y INT NOT NULL, z INT NOT NULL);
            CREATE TABLE dbo.S (Id INT NOT NULL CONSTRAINT PK_S PRIMARY KEY, V INT NOT NULL);
            CREATE TABLE dbo.T (Id INT NOT NULL CONSTRAINT PK_T PRIMARY KEY, V INT NOT NULL);
            CREATE TABLE dbo.C (x INT NOT NULL);
            CREATE TABLE dbo.D (x INT NOT NULL);
            GO
            WITH N AS (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects a CROSS JOIN sys.all_objects b) INSERT dbo.A SELECT n % 100, (n % 100) % 10, n % 7 FROM N;
            WITH N AS (SELECT TOP (2000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects a CROSS JOIN sys.all_objects b) INSERT dbo.B SELECT n % 50, (n % 50) % 10, n % 5 FROM N;
            WITH N AS (SELECT TOP (2000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects a CROSS JOIN sys.all_objects b) INSERT dbo.S SELECT n, n % 10 FROM N;
            WITH N AS (SELECT TOP (2000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects a CROSS JOIN sys.all_objects b) INSERT dbo.T SELECT n + 1000, n % 10 FROM N;
            WITH N AS (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects a CROSS JOIN sys.all_objects b) INSERT dbo.C SELECT (n % 100) * 10 FROM N;
            WITH N AS (SELECT TOP (2000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects a CROSS JOIN sys.all_objects b) INSERT dbo.D SELECT (n % 50) * 10 FROM N;
            GO
            CREATE STATISTICS S_AXY ON dbo.A (x, y) WITH FULLSCAN;
            CREATE STATISTICS S_BXY ON dbo.B (x, y) WITH FULLSCAN;
            CREATE STATISTICS S_CX ON dbo.C (x) WITH FULLSCAN;
            CREATE STATISTICS S_AZ ON dbo.A (z) WITH FULLSCAN;
            CREATE STATISTICS S_BZ ON dbo.B (z) WITH FULLSCAN;
            CREATE STATISTICS S_DX ON dbo.D (x) WITH FULLSCAN;
            UPDATE STATISTICS dbo.A WITH FULLSCAN;
            UPDATE STATISTICS dbo.B WITH FULLSCAN;
            UPDATE STATISTICS dbo.S WITH FULLSCAN;
            UPDATE STATISTICS dbo.T WITH FULLSCAN;
            """,
            Name);
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(Name);
}

[Trait("Category", "Oracle")]
public sealed class UnionPlanOracleTests(UnionPlanDatabase database) : IClassFixture<UnionPlanDatabase>
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    [Theory]
    [InlineData("SELECT x, y FROM dbo.A UNION SELECT x, y FROM dbo.B OPTION (MAXDOP 1)")]
    [InlineData("SELECT x, y FROM dbo.A UNION SELECT x, y FROM dbo.B OPTION (MAXDOP 1, USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION'))")]
    [InlineData("SELECT x, y FROM dbo.A UNION SELECT x, y FROM dbo.B OPTION (HASH UNION, MAXDOP 1)")]
    [InlineData("SELECT x, y FROM dbo.A UNION SELECT x, y FROM dbo.B OPTION (MERGE UNION, MAXDOP 1)")]
    [InlineData("SELECT x, y FROM dbo.A UNION SELECT x, y FROM dbo.B OPTION (CONCAT UNION, MAXDOP 1)")]
    [InlineData("SELECT Id, V FROM dbo.S UNION SELECT Id, V FROM dbo.T OPTION (MAXDOP 1)")]
    [InlineData("SELECT Id, V FROM dbo.S UNION SELECT Id, V FROM dbo.T OPTION (MERGE UNION, MAXDOP 1)")]
    [InlineData("SELECT Id, V FROM dbo.S UNION SELECT Id, V FROM dbo.T OPTION (HASH UNION, MAXDOP 1)")]
    [InlineData("SELECT Id, V FROM dbo.S UNION SELECT Id, V FROM dbo.T ORDER BY Id OPTION (MAXDOP 1)")]
    [InlineData("SELECT x, y FROM dbo.A UNION SELECT x, y FROM dbo.B UNION SELECT Id, V FROM dbo.S UNION SELECT Id, V FROM dbo.T OPTION (HASH UNION, MAXDOP 1)")]
    [InlineData("SELECT x, y FROM dbo.A UNION SELECT x, y FROM dbo.B UNION SELECT Id, V FROM dbo.S OPTION (MERGE UNION, MAXDOP 1)")]
    [InlineData("SELECT x, y FROM dbo.A UNION ALL SELECT x, y FROM dbo.B OPTION (MERGE UNION, MAXDOP 1)")]
    [InlineData("SELECT x, y FROM dbo.A UNION ALL SELECT x, y FROM dbo.B UNION ALL SELECT Id, V FROM dbo.S OPTION (MAXDOP 1)")]
    [InlineData("SELECT x, y FROM (SELECT x, y FROM dbo.A UNION ALL SELECT x, y FROM dbo.B) u GROUP BY x, y OPTION (MAXDOP 1)")]
    [InlineData("SELECT x FROM dbo.A UNION SELECT x FROM dbo.B OPTION (MAXDOP 1)")]
    [InlineData("SELECT x, z FROM dbo.A UNION SELECT x, z FROM dbo.B OPTION (MAXDOP 1)")]
    [InlineData("SELECT x FROM dbo.C UNION SELECT x FROM dbo.D OPTION (MAXDOP 1)")]
    [InlineData("SELECT x, y FROM dbo.A UNION SELECT x, z FROM dbo.B OPTION (HASH UNION, MAXDOP 1)")]
    public async Task Plan_MatchesShowplanShapeAndRows(string sql)
    {
        var connectionString = Options.BuildConnectionString(database.Name);
        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var parsed = SqlScriptParser.ParseText("oracle.sql", sql);
        Assert.False(parsed.HasErrors);
        var select = Assert.IsType<SelectStatement>(((TSqlScript)parsed.Fragment!).Batches[0].Statements[0]);
        var result = CascadesEngine.Optimize(select, catalog, CardinalityModelOptions.New(170), CostModelContext.From(catalog, statementMaxDop: 1));
        Assert.True(result.Plan is not null, result.UnmodeledReason);

        var server = (await ShowplanAsync(connectionString, sql))
            .Descendants(Ns + "RelOp")
            .Where(op => (string?)op.Attribute("PhysicalOp") != "Compute Scalar")
            .ToList();
        var nodes = new List<PhysicalPlanNode>();
        Flatten(result.Plan!, nodes);

        var expected = string.Join(",", server.Select(ServerShape));
        var actual = string.Join(",", nodes.Select(NodeShape));
        var costs = $"\nserver\n{string.Join("\n", server.Select(ServerCost))}\nSilentScan\n{string.Join("\n", nodes.Select(NodeCost))}";
        Assert.True(expected == actual, $"server {expected} vs SilentScan {actual}{costs}");
        for (var i = 0; i < nodes.Count; i++)
        {
            AssertClose($"{sql} node {i} {NodeShape(nodes[i])} rows{costs}\n", nodes[i].EstimatedRows, D(server[i], "EstimateRows"));
            AssertClose($"{sql} node {i} {NodeShape(nodes[i])} subtree{costs}\n", nodes[i].Cost.SubtreeCost, D(server[i], "EstimatedTotalSubtreeCost"));
        }
    }

    private static async Task<XDocument> ShowplanAsync(string connectionString, string sql)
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
        return XDocument.Parse((string)(await command.ExecuteScalarAsync())!);
    }

    private static string ServerShape(XElement op) =>
        Shorten(op.Attribute("PhysicalOp")!.Value)
        + string.Concat(op.Elements().Elements(Ns + "Object").Select(item => ":" + item.Attribute("Table")!.Value.Trim('[', ']')));

    private static string ServerCost(XElement op) => string.Create(
        CultureInfo.InvariantCulture,
        $"{ServerShape(op)} rows={D(op, "EstimateRows")} io={D(op, "EstimateIO")} cpu={D(op, "EstimateCPU")} subtree={D(op, "EstimatedTotalSubtreeCost")}");

    private static string NodeCost(PhysicalPlanNode node) => string.Create(
        CultureInfo.InvariantCulture,
        $"{NodeShape(node)} rows={node.EstimatedRows} io={node.Cost.IoCost} cpu={node.Cost.CpuCost} subtree={node.Cost.SubtreeCost}");

    private static string NodeShape(PhysicalPlanNode node) =>
        (node.Description == "Concatenation (Merge)" ? "Merge" : Shorten(node.Kind.ToString())) + (node.Metadata?.Table is { } table ? ":" + table.Name : string.Empty);

    private static string Shorten(string name) =>
        name.Replace(" ", "", StringComparison.Ordinal)
            .Replace("NestedLoopsJoin", "NestedLoops", StringComparison.Ordinal)
            .Replace("MergeJoin", "Merge", StringComparison.Ordinal)
            .Replace("HashJoin", "Hash", StringComparison.Ordinal)
            .Replace("HashAggregate", "Hash", StringComparison.Ordinal)
            .Replace("HashMatch", "Hash", StringComparison.Ordinal)
            .Replace("HashUnion", "Hash", StringComparison.Ordinal)
            .Replace("MergeUnion", "Merge", StringComparison.Ordinal);

    private static void Flatten(PhysicalPlanNode node, List<PhysicalPlanNode> into)
    {
        into.Add(node);
        foreach (var child in node.Children)
        {
            Flatten(child, into);
        }
    }
}
