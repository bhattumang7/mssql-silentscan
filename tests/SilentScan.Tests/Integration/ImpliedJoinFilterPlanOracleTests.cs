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

public sealed class ImpliedJoinFilterDatabase : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    public string Name { get; } = $"{nameof(ImpliedJoinFilterPlanOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(Name);
        await new DatabaseProvisioner(Options).SetCompatibilityLevelAsync(Name, 170);
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.L (Id INT NOT NULL CONSTRAINT PK_L PRIMARY KEY, K INT NOT NULL, V INT NOT NULL, S VARCHAR(20) NOT NULL);
            CREATE TABLE dbo.R (Id INT NOT NULL CONSTRAINT PK_R PRIMARY KEY, K INT NOT NULL, V INT NOT NULL, S VARCHAR(20) NOT NULL);
            CREATE TABLE dbo.C (Id INT NOT NULL CONSTRAINT PK_C PRIMARY KEY, K INT NOT NULL CONSTRAINT CK_C CHECK (K <= 100));
            GO
            WITH N AS (SELECT TOP (2000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects a CROSS JOIN sys.all_objects b) INSERT dbo.L(Id, K, V, S) SELECT n, n % 1000, n, CONCAT('name-', n % 500) FROM N;
            WITH N AS (SELECT TOP (100000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects a CROSS JOIN sys.all_objects b) INSERT dbo.R(Id, K, V, S) SELECT n, n % 1000, n, CONCAT('name-', n % 500) FROM N;
            WITH N AS (SELECT TOP (100) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects) INSERT dbo.C(Id, K) SELECT n, n FROM N;
            GO
            CREATE INDEX IX_R_K ON dbo.R (K);
            CREATE INDEX IX_R_S ON dbo.R (S);
            CREATE STATISTICS st_L_K ON dbo.L (K) WITH FULLSCAN;
            CREATE STATISTICS st_L_S ON dbo.L (S) WITH FULLSCAN;
            CREATE STATISTICS st_C_K ON dbo.C (K) WITH FULLSCAN;
            UPDATE STATISTICS dbo.L WITH FULLSCAN;
            UPDATE STATISTICS dbo.R WITH FULLSCAN;
            UPDATE STATISTICS dbo.C WITH FULLSCAN;
            """,
            Name);
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(Name);
}

[Trait("Category", "Oracle")]
public sealed class ImpliedJoinFilterPlanOracleTests(ImpliedJoinFilterDatabase database) : IClassFixture<ImpliedJoinFilterDatabase>
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    [Theory]
    [InlineData("SELECT l.V, r.V FROM dbo.L l INNER JOIN dbo.R r ON l.Id = r.Id WHERE l.Id <= 500 OPTION (MAXDOP 1)")]
    [InlineData("SELECT l.V, r.Id FROM dbo.L l INNER JOIN dbo.R r ON l.K = r.K WHERE l.K BETWEEN 5 AND 9 OPTION (MAXDOP 1)")]
    [InlineData("SELECT l.V, r.Id FROM dbo.L l INNER JOIN dbo.R r ON l.K = r.K WHERE l.K IN (9, 5, 7) OPTION (MAXDOP 1)")]
    [InlineData("SELECT l.V, r.Id FROM dbo.L l INNER JOIN dbo.R r ON l.K = r.K WHERE l.K = 5 OPTION (MAXDOP 1)")]
    [InlineData("SELECT l.V, r.V FROM dbo.L l INNER JOIN dbo.R r ON l.Id = r.Id WHERE l.Id = 500 OPTION (MAXDOP 1)")]
    [InlineData("SELECT l.V, r.V FROM dbo.L l LEFT JOIN dbo.R r ON l.Id = r.Id WHERE l.Id <= 500 OPTION (MAXDOP 1)")]
    [InlineData("SELECT l.V FROM dbo.L l WHERE l.Id <= 500 AND EXISTS (SELECT 1 FROM dbo.R r WHERE r.Id = l.Id) OPTION (MAXDOP 1)")]
    [InlineData("SELECT l.V FROM dbo.L l WHERE l.Id <= 500 AND NOT EXISTS (SELECT 1 FROM dbo.R r WHERE r.Id = l.Id) OPTION (MAXDOP 1)")]
    [InlineData("SELECT c.K, r.Id FROM dbo.C c INNER JOIN dbo.R r ON c.K = r.K OPTION (MAXDOP 1)")]
    [InlineData("SELECT g.K, r.Id FROM (SELECT K, COUNT(*) AS n FROM dbo.L GROUP BY K) g INNER JOIN dbo.R r ON g.K = r.K WHERE g.K <= 20 OPTION (MAXDOP 1)")]
    [InlineData("SELECT l.V, r.Id FROM dbo.L l INNER JOIN dbo.R r ON l.S = r.S WHERE l.S LIKE 'name-1%' OPTION (MAXDOP 1)")]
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
        Shorten(node.Kind.ToString()) + (node.Metadata?.Table is { } table ? ":" + table.Name : string.Empty);

    private static string Shorten(string name) =>
        name.Replace(" ", "", StringComparison.Ordinal)
            .Replace("NestedLoopsJoin", "NestedLoops", StringComparison.Ordinal)
            .Replace("MergeJoin", "Merge", StringComparison.Ordinal)
            .Replace("HashJoin", "Hash", StringComparison.Ordinal)
            .Replace("HashAggregate", "Hash", StringComparison.Ordinal)
            .Replace("HashMatch", "Hash", StringComparison.Ordinal);

    private static void Flatten(PhysicalPlanNode node, List<PhysicalPlanNode> into)
    {
        into.Add(node);
        foreach (var child in node.Children)
        {
            Flatten(child, into);
        }
    }
}
