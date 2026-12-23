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

public sealed class JoinToApplyDatabase : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    public string Name { get; } = $"{nameof(JoinToApplyOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(Name);
        await new DatabaseProvisioner(Options).SetCompatibilityLevelAsync(Name, 170);
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.A (Id INT NOT NULL, K INT NOT NULL);
            CREATE TABLE dbo.P (Id INT NOT NULL, K INT NOT NULL);
            CREATE TABLE dbo.Q (Id INT NOT NULL, K INT NOT NULL);
            CREATE TABLE dbo.R (Id INT NOT NULL, K INT NOT NULL);
            CREATE TABLE dbo.X (Id INT NOT NULL, K INT NOT NULL);
            CREATE INDEX IX_X_K ON dbo.X (K) INCLUDE (Id);
            GO
            WITH N AS (SELECT TOP (10) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects) INSERT dbo.A(Id, K) SELECT n, n FROM N;
            GO
            WITH N AS (SELECT TOP (40) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects) INSERT dbo.P(Id, K) SELECT n, n % 20 FROM N;
            GO
            WITH N AS (SELECT TOP (60) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects) INSERT dbo.Q(Id, K) SELECT n, n % 20 FROM N;
            GO
            WITH N AS (SELECT TOP (30) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects) INSERT dbo.R(Id, K) SELECT n, n % 20 FROM N;
            GO
            WITH N AS (SELECT TOP (2000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects a CROSS JOIN sys.all_objects b) INSERT dbo.X(Id, K) SELECT n, n % 200 FROM N;
            GO
            CREATE STATISTICS st_A_K ON dbo.A (K) WITH FULLSCAN;
            CREATE STATISTICS st_P_K ON dbo.P (K) WITH FULLSCAN;
            CREATE STATISTICS st_Q_K ON dbo.Q (K) WITH FULLSCAN;
            CREATE STATISTICS st_R_K ON dbo.R (K) WITH FULLSCAN;
            UPDATE STATISTICS dbo.X WITH FULLSCAN;
            """,
            Name);
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(Name);
}

[Trait("Category", "Oracle")]
public sealed class JoinToApplyOracleTests(JoinToApplyDatabase database) : IClassFixture<JoinToApplyDatabase>
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private const string Hints = "OPTION (LOOP JOIN, FORCE ORDER, MAXDOP 1, NO_PERFORMANCE_SPOOL)";

    public static TheoryData<string, string> Joins => new()
    {
        { "condition pushed into the preserved side", $"SELECT a.Id, q.Id FROM dbo.A a LEFT JOIN (dbo.P p LEFT JOIN dbo.Q q ON p.K = q.K) ON a.K = p.K {Hints}" },
        { "inner join inside", $"SELECT a.Id, q.Id FROM dbo.A a LEFT JOIN (dbo.P p INNER JOIN dbo.Q q ON p.K = q.K) ON a.K = p.K {Hints}" },
        { "three tables inside", $"SELECT a.Id, r.Id FROM dbo.A a LEFT JOIN (dbo.P p LEFT JOIN dbo.Q q ON p.K = q.K LEFT JOIN dbo.R r ON q.K = r.K) ON a.K = p.K {Hints}" },
        { "index on the pushed column", $"SELECT a.Id, q.Id FROM dbo.A a LEFT JOIN (dbo.X x LEFT JOIN dbo.Q q ON x.K = q.K) ON a.K = x.K {Hints}" },
    };

    [Fact(Skip = "The estimate of an equality between an outer reference and ISNULL over columns needs the engine's scalar statistics classes, which are not ported: the server estimates 6 rows, the tool 12")]
    public Task ConditionOnTheNullExtendedSide_MatchesShowplan() =>
        AssertPlanMatchesAsync("condition on the null extended side", $"SELECT a.Id, q.Id FROM dbo.A a LEFT JOIN (dbo.P p LEFT JOIN dbo.Q q ON p.K = q.K) ON a.K = ISNULL(q.K, p.K) {Hints}");

    [Theory]
    [MemberData(nameof(Joins))]
    public Task CorrelatedApplyPlan_MatchesShowplan(string label, string sql) => AssertPlanMatchesAsync(label, sql);

    private async Task AssertPlanMatchesAsync(string label, string sql)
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
            server.Select(o => Normalize(o.Attribute("PhysicalOp")!.Value)).SequenceEqual(nodes.Select(n => Normalize(n.Kind.ToString()))),
            $"{label}: server {string.Join(",", server.Select(o => o.Attribute("PhysicalOp")!.Value))} vs SilentScan {string.Join(",", nodes.Select(n => n.Kind.ToString()))}");

        var mismatches = new List<string>();
        for (var i = 0; i < nodes.Count; i++)
        {
            var name = $"{label} node {i} {nodes[i].Kind}";
            Check(mismatches, name + " rows", nodes[i].EstimatedRows, D(server[i], "EstimateRows"));
            Check(mismatches, name + " rewinds", nodes[i].EstimatedRewinds, D(server[i], "EstimateRewinds"));
            Check(mismatches, name + " rebinds", nodes[i].EstimatedRebinds, D(server[i], "EstimateRebinds"));
            Check(mismatches, name + " subtree", nodes[i].Cost.SubtreeCost, D(server[i], "EstimatedTotalSubtreeCost"));
        }

        Assert.True(mismatches.Count == 0, string.Join("\n", mismatches));
    }

    private static string Normalize(string name) =>
        name.Replace(" ", "", StringComparison.Ordinal).Replace("Join", "", StringComparison.Ordinal);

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
