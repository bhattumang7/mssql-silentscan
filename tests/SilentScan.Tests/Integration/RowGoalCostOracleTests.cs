using System.Xml.Linq;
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

[Trait("Category", "Oracle")]
public sealed class RowGoalCostOracleTests : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private readonly string _databaseName = $"{nameof(RowGoalCostOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);
        await new DatabaseProvisioner(Options).SetCompatibilityLevelAsync(_databaseName, 170);
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.T (
                Id INT NOT NULL PRIMARY KEY CLUSTERED,
                K INT NOT NULL,
                Pad CHAR(100) NOT NULL DEFAULT 'x'
            );
            GO
            CREATE INDEX IX_T_K ON dbo.T (K);
            GO
            CREATE TABLE dbo.U (
                Id INT NOT NULL PRIMARY KEY CLUSTERED,
                K INT NOT NULL,
                Pad CHAR(100) NOT NULL DEFAULT 'x'
            );
            GO
            CREATE INDEX IX_U_K ON dbo.U (K);
            GO
            WITH N AS (
                SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT INTO dbo.T (Id, K)
            SELECT n, ((n - 1) % 500) + 1 FROM N;
            GO
            WITH N AS (
                SELECT TOP (5000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT INTO dbo.U (Id, K)
            SELECT n, ((n - 1) % 500) + 1 FROM N;
            GO
            UPDATE STATISTICS dbo.T WITH FULLSCAN;
            UPDATE STATISTICS dbo.U WITH FULLSCAN;
            GO
            CREATE TABLE dbo.HjA (k INT NOT NULL, x INT NOT NULL);
            CREATE TABLE dbo.HjB (k INT NOT NULL, y INT NOT NULL);
            GO
            INSERT dbo.HjA (k, x)
            SELECT n, n % 7 FROM (SELECT TOP (100000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS n
                FROM sys.all_columns p CROSS JOIN sys.all_columns q) AS s;
            INSERT dbo.HjB (k, y)
            SELECT n % 100, n % 11 FROM (SELECT TOP (10000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) - 1 AS n
                FROM sys.all_columns p CROSS JOIN sys.all_columns q) AS s;
            GO
            CREATE STATISTICS sk ON dbo.HjA (k) WITH FULLSCAN;
            CREATE STATISTICS sx ON dbo.HjA (x) WITH FULLSCAN;
            CREATE STATISTICS sk ON dbo.HjB (k) WITH FULLSCAN;
            CREATE STATISTICS sy ON dbo.HjB (y) WITH FULLSCAN;
            GO
            """,
            Options.BuildConnectionString(_databaseName));
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    [Fact]
    public async Task TopWithTies_PropagatesNonZeroRowGoal_MatchesShowplan()
    {
        const string sql = "SELECT TOP (10) WITH TIES t.Id FROM dbo.T t ORDER BY t.Id OPTION (MAXDOP 1)";
        var (plan, serverTop) = await OptimizeBothAsync(sql);

        Assert.Equal(PhysicalOperatorKind.Top, plan.Kind);
        Assert.True(plan.ActiveRowGoal > 0.0);
        var serverChild = FirstChildRelOp(serverTop);
        Assert.True(D(serverChild, "EstimateRows") < 10000.0);
        Assert.True(plan.Children[0].ActiveRowGoal > 0.0);
    }

    [Fact]
    public async Task StreamAggregate_PropagatesChildRowGoalAndInterpolatesCost_MatchesShowplan()
    {
        const string sql = "SELECT TOP (5) t.K, COUNT(*) AS C FROM dbo.T t GROUP BY t.K OPTION (MAXDOP 1, ORDER GROUP)";
        var (plan, serverTop) = await OptimizeBothAsync(sql);

        var agg = plan.Children[0];
        Assert.Equal(PhysicalOperatorKind.StreamAggregate, agg.Kind);
        var scan = agg.Children[0];
        var serverScan = serverTop.Descendants(Ns + "RelOp").First(o => o.Attribute("PhysicalOp")!.Value == "Index Scan");
        AssertWithinRatio("stream agg child goal", scan.ActiveRowGoal, D(serverScan, "EstimateRows"), 1e-4);
        AssertWithinRatio("stream agg top subtree", plan.Cost.SubtreeCost, D(serverTop, "EstimatedTotalSubtreeCost"), 0.03);
    }

    [Fact]
    public async Task FlowDistinct_PropagatesChildRowGoalAndInterpolatesCost_MatchesShowplan()
    {
        const string sql = "SELECT DISTINCT TOP (5) t.K FROM dbo.T t OPTION (MAXDOP 1, HASH GROUP)";
        var (plan, serverTop) = await OptimizeBothAsync(sql);

        var hash = plan.Children[0];
        Assert.Equal(PhysicalOperatorKind.HashAggregate, hash.Kind);
        var scan = hash.Children[0];
        var serverScan = serverTop.Descendants(Ns + "RelOp").First(o => o.Attribute("PhysicalOp")!.Value == "Index Scan");
        AssertWithinRatio("flow distinct child goal", scan.ActiveRowGoal, D(serverScan, "EstimateRows"), 1e-3);
        AssertWithinRatio("flow distinct top subtree", plan.Cost.SubtreeCost, D(serverTop, "EstimatedTotalSubtreeCost"), 0.01);
    }

    [Fact]
    public async Task MergeJoin_PropagatesChildRowGoalsAndInterpolatesCost_MatchesShowplan()
    {
        const string sql = "SELECT TOP (5) t.Id, u.Id FROM dbo.T t JOIN dbo.U u ON t.Id = u.Id OPTION (MAXDOP 1, MERGE JOIN)";
        var (plan, serverTop) = await OptimizeBothAsync(sql);

        var merge = plan.Children[0];
        Assert.Equal(PhysicalOperatorKind.MergeJoin, merge.Kind);
        var serverMerge = FirstChildRelOp(serverTop);
        var serverScans = serverMerge.Elements().Where(e => e.Name != Ns + "OutputList").SelectMany(e => e.Elements(Ns + "RelOp")).ToList();
        Assert.Equal(2, serverScans.Count);
        var silentGoals = merge.Children.Select(c => c.ActiveRowGoal).OrderBy(g => g).ToList();
        var serverGoals = serverScans.Select(s => D(s, "EstimateRows")).OrderBy(g => g).ToList();
        AssertWithinRatio("merge smaller goal", silentGoals[0], serverGoals[0], 1e-4);
        AssertWithinRatio("merge larger goal", silentGoals[1], serverGoals[1], 1e-4);
        AssertWithinRatio("merge top subtree", plan.Cost.SubtreeCost, D(serverTop, "EstimatedTotalSubtreeCost"), 0.06);
    }

    [Theory]
    [InlineData("a.k = b.k AND a.x < b.y")]
    [InlineData("a.k = b.k")]
    public async Task OuterHashJoin_ProbeRowGoal_MatchesShowplan(string predicate)
    {
        var sql = $"SELECT TOP (1000) a.k, a.x, b.y FROM dbo.HjA a LEFT OUTER JOIN dbo.HjB b ON {predicate} OPTION (HASH JOIN, FORCE ORDER, MAXDOP 1)";
        var (plan, serverTop) = await OptimizeBothAsync(sql);

        var join = plan.Children[0];
        Assert.Equal(PhysicalOperatorKind.HashJoin, join.Kind);
        var serverProbe = serverTop.Descendants(Ns + "RelOp")
            .Single(o => o.Attribute("PhysicalOp")!.Value == "Table Scan" && TableOf(o) == "HjB");
        AssertWithinRatio("outer hash probe goal", join.Children[1].ActiveRowGoal, D(serverProbe, "EstimateRows"), 1e-3);
    }

    [Fact]
    public async Task OperatorsUnderARowGoal_RootSubtreeCost_MatchesShowplan()
    {
        (string Select, string Hints, PhysicalOperatorKind Kind)[] shapes =
        [
            ("b.y, a.x FROM dbo.HjB b JOIN dbo.HjA a ON a.k = b.k", "HASH JOIN, FORCE ORDER, MAXDOP 1", PhysicalOperatorKind.HashJoin),
            ("t.Id, u.K FROM dbo.T t JOIN dbo.U u ON t.Id = u.Id", "MERGE JOIN, MAXDOP 1", PhysicalOperatorKind.MergeJoin),
            ("t.Id, u.K FROM dbo.T t JOIN dbo.U u ON u.Id = t.Id", "LOOP JOIN, FORCE ORDER, MAXDOP 1", PhysicalOperatorKind.NestedLoopsJoin),
            ("a.k, COUNT(*) AS c FROM dbo.HjA a GROUP BY a.k", "ORDER GROUP, MAXDOP 1", PhysicalOperatorKind.StreamAggregate),
            ("a.k, a.x FROM dbo.HjA a ORDER BY a.x", "MAXDOP 1", PhysicalOperatorKind.Sort),
        ];
        (string Top, string Fast)[] goals = [("TOP (1) ", ""), ("TOP (10) ", ""), ("TOP (100) ", ""), ("", "FAST 10, ")];
        var cs = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(cs).ReadAsync();
        var failures = new List<string>();
        foreach (var (select, hints, kind) in shapes)
        {
            foreach (var (top, fast) in goals)
            {
                var sql = $"SELECT {top}{select} OPTION ({fast}{hints})";
                var parsed = SqlScriptParser.ParseText("oracle.sql", sql);
                Assert.False(parsed.HasErrors);
                var statement = Assert.IsType<Microsoft.SqlServer.TransactSql.ScriptDom.SelectStatement>(
                    ((Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript)parsed.Fragment!).Batches[0].Statements[0]);
                var result = CascadesEngine.Optimize(statement, catalog, CardinalityModelOptions.New(170), CostModelContext.From(catalog, statementMaxDop: 1));
                Assert.NotNull(result.Plan);
                var server = (await GetPlanAsync(cs, sql)).Descendants(Ns + "RelOp").First();
                var expected = D(server, "EstimatedTotalSubtreeCost");
                var actual = result.Plan!.Cost.SubtreeCost;
                if (!Contains(result.Plan, kind) || Math.Abs(actual - expected) > Math.Max(1e-6, expected * 0.03))
                {
                    failures.Add($"{sql}: SilentScan={actual:F7} ({result.Plan.Signature()}), SQLServer={expected:F7}");
                }
            }
        }

        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    [Theory]
    [InlineData("SELECT TOP (10) a.x FROM dbo.HjA a WHERE EXISTS (SELECT 1 FROM dbo.HjB b WHERE b.k = a.k) OPTION (HASH JOIN, MAXDOP 1)")]
    [InlineData("SELECT a.x FROM dbo.HjA a WHERE EXISTS (SELECT 1 FROM dbo.HjB b WHERE b.k = a.k) OPTION (HASH JOIN, MAXDOP 1)")]
    [InlineData("SELECT t.K FROM dbo.T t WHERE t.Id = 1 ORDER BY t.Pad OPTION (MAXDOP 1)")]
    [InlineData("SELECT TOP (1) a.x, b.y FROM dbo.HjA a JOIN dbo.HjB b ON a.k = b.k OPTION (HASH JOIN, FORCE ORDER, MAXDOP 1)")]
    public async Task SemiJoinSortAndHashShapes_RootSubtreeCost_MatchesShowplan(string sql)
    {
        var cs = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(cs).ReadAsync();
        var parsed = SqlScriptParser.ParseText("oracle.sql", sql);
        Assert.False(parsed.HasErrors);
        var select = Assert.IsType<Microsoft.SqlServer.TransactSql.ScriptDom.SelectStatement>(
            ((Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript)parsed.Fragment!).Batches[0].Statements[0]);
        var result = CascadesEngine.Optimize(select, catalog, CardinalityModelOptions.New(170), CostModelContext.From(catalog, statementMaxDop: 1));
        Assert.NotNull(result.Plan);
        var server = (await GetPlanAsync(cs, sql)).Descendants(Ns + "RelOp").ToList();

        if (server.TrueForAll(o => o.Attribute("PhysicalOp")!.Value != "Sort"))
        {
            Assert.False(Contains(result.Plan!, PhysicalOperatorKind.Sort), result.Plan!.Signature());
        }

        AssertWithinRatio("root subtree", result.Plan!.Cost.SubtreeCost, D(server[0], "EstimatedTotalSubtreeCost"), 0.03);
    }

    private static bool Contains(PhysicalPlanNode node, PhysicalOperatorKind kind) =>
        node.Kind == kind || node.Children.Any(child => Contains(child, kind));

    private async Task<(PhysicalPlanNode Plan, XElement ServerTop)> OptimizeBothAsync(string sql)
    {
        var cs = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(cs).ReadAsync();
        var parsed = SqlScriptParser.ParseText("oracle.sql", sql);
        Assert.False(parsed.HasErrors);
        var select = Assert.IsType<Microsoft.SqlServer.TransactSql.ScriptDom.SelectStatement>(
            ((Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript)parsed.Fragment!).Batches[0].Statements[0]);
        var result = CascadesEngine.Optimize(select, catalog, CardinalityModelOptions.New(170), CostModelContext.From(catalog, statementMaxDop: 1));
        Assert.NotNull(result.Plan);
        var plan = await GetPlanAsync(cs, sql);
        var serverTop = plan.Descendants(Ns + "RelOp").First(o => o.Attribute("PhysicalOp")!.Value == "Top");
        return (result.Plan!, serverTop);
    }

    private static XElement FirstChildRelOp(XElement relOp) =>
        relOp.Elements().Where(e => e.Name != Ns + "OutputList").SelectMany(e => e.Elements(Ns + "RelOp")).First();

    private static void AssertWithinRatio(string label, double actual, double expected, double tolerance)
    {
        var allowed = Math.Max(1e-6, expected * tolerance);
        Assert.True(
            Math.Abs(actual - expected) <= allowed,
            $"{label}: SilentScan={actual:F7}, SQLServer={expected:F7}");
    }
}
