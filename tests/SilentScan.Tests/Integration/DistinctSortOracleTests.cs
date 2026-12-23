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

public sealed class DistinctSortDatabase : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    public string Name { get; } = $"{nameof(DistinctSortOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(Name);
        await new DatabaseProvisioner(Options).SetCompatibilityLevelAsync(Name, 170);
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.H (Id INT NOT NULL, A INT NOT NULL, B INT NOT NULL);
            CREATE TABLE dbo.I (Id INT NOT NULL, A INT NOT NULL, B INT NOT NULL);
            CREATE INDEX IX_I_AB ON dbo.I (A, B);
            GO
            WITH N AS (SELECT TOP (5000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects a CROSS JOIN sys.all_objects b) INSERT dbo.H(Id, A, B) SELECT n, n % 50, n % 7 FROM N;
            INSERT dbo.I(Id, A, B) SELECT Id, A, B FROM dbo.H;
            GO
            CREATE STATISTICS st_H_A ON dbo.H (A) WITH FULLSCAN;
            CREATE STATISTICS st_H_B ON dbo.H (B) WITH FULLSCAN;
            CREATE STATISTICS st_I_B ON dbo.I (B) WITH FULLSCAN;
            UPDATE STATISTICS dbo.I WITH FULLSCAN;
            """,
            Name);
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(Name);
}

[Trait("Category", "Oracle")]
public sealed class DistinctSortOracleTests(DistinctSortDatabase database) : IClassFixture<DistinctSortDatabase>
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    public static TheoryData<string, string> Queries
    {
        get
        {
            var data = new TheoryData<string, string>();
            foreach (var table in new[] { "dbo.H", "dbo.I" })
            {
                var shapes = new[]
                {
                    ("distinct one column", $"SELECT DISTINCT A FROM {table}"),
                    ("distinct two columns", $"SELECT DISTINCT A, B FROM {table}"),
                    ("group by without aggregates", $"SELECT A FROM {table} GROUP BY A"),
                    ("unused count", $"SELECT d.A FROM (SELECT A, COUNT(*) AS C FROM {table} GROUP BY A) AS d"),
                };
                foreach (var (label, select) in shapes)
                {
                    foreach (var hint in new[] { "MAXDOP 1, ORDER GROUP", "MAXDOP 1, HASH GROUP", "MAXDOP 1" })
                    {
                        data.Add($"{label} {table} {hint}", $"{select} OPTION ({hint})");
                    }
                }
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Queries))]
    public async Task GroupingPlan_MatchesShowplan(string label, string sql)
    {
        var cs = Options.BuildConnectionString(database.Name);
        var catalog = await new LiveCatalogReader(cs).ReadAsync();
        var parsed = SqlScriptParser.ParseText("oracle.sql", sql);
        Assert.False(parsed.HasErrors);
        var select = Assert.IsType<SelectStatement>(((TSqlScript)parsed.Fragment!).Batches[0].Statements[0]);
        var result = CascadesEngine.Optimize(select, catalog, CardinalityModelOptions.New(170), CostModelContext.From(catalog, statementMaxDop: 1));
        Assert.NotNull(result.Plan);

        var plan = await GetPlanAsync(cs, sql);
        var server = plan.Descendants(Ns + "RelOp").Where(o => o.Attribute("PhysicalOp")!.Value != "Compute Scalar").ToList();
        var nodes = new List<PhysicalPlanNode>();
        Flatten(result.Plan!, nodes);

        Assert.True(
            server.Select(ServerShape).SequenceEqual(nodes.Select(NodeShape)),
            $"{label}: server {string.Join(",", server.Select(ServerShape))} vs SilentScan {string.Join(",", nodes.Select(NodeShape))}");

        var mismatches = new List<string>();
        for (var i = 0; i < nodes.Count; i++)
        {
            var name = $"{label} node {i} {nodes[i].Kind}";
            Check(mismatches, name + " rows", nodes[i].EstimatedRows, D(server[i], "EstimateRows"));
            Check(mismatches, name + " subtree", nodes[i].Cost.SubtreeCost, D(server[i], "EstimatedTotalSubtreeCost"));
        }

        Assert.True(mismatches.Count == 0, string.Join("\n", mismatches));
    }

    private static string ServerShape(XElement op) =>
        Normalize(op.Attribute("PhysicalOp")!.Value) + (op.Attribute("LogicalOp")!.Value == "Distinct Sort" ? ":distinct" : string.Empty);

    private static string NodeShape(PhysicalPlanNode node) =>
        Normalize(node.Kind.ToString()) + (node.Description.Contains("Distinct Sort", StringComparison.Ordinal) ? ":distinct" : string.Empty);

    private static string Normalize(string name) =>
        name.Replace(" ", "", StringComparison.Ordinal).Replace("HashMatch", "HashAggregate", StringComparison.Ordinal);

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
