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
public sealed class ParallelNestedLoopSingleOuterRowOracleTests : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private readonly string _databaseName = $"{nameof(ParallelNestedLoopSingleOuterRowOracleTests)}_{Guid.NewGuid():N}";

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
            CREATE TABLE dbo.U (
                Id INT NOT NULL PRIMARY KEY CLUSTERED,
                K INT NOT NULL,
                Pad CHAR(800) NOT NULL DEFAULT 'x'
            );
            GO
            WITH N AS (
                SELECT TOP (1000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects
            )
            INSERT INTO dbo.T (Id, K) SELECT n, n FROM N;
            GO
            WITH N AS (
                SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT INTO dbo.U (Id, K) SELECT n, n % 1000 FROM N;
            GO
            UPDATE STATISTICS dbo.T WITH FULLSCAN;
            UPDATE STATISTICS dbo.U WITH FULLSCAN;
            GO
            """,
            Options.BuildConnectionString(_databaseName));
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    [Theory]
    [InlineData("SELECT t.Id, u.Id FROM dbo.T t INNER JOIN dbo.U u ON t.K = u.K WHERE t.Id = 1 OPTION (MAXDOP 4, LOOP JOIN)")]
    [InlineData("SELECT t.Id, u.Id FROM dbo.T t INNER JOIN dbo.U u ON t.K = u.K WHERE t.Id = 1 OPTION (MAXDOP 4, LOOP JOIN, USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE'))")]
    public async Task SingleOuterRowNestedLoop_OuterExchange_MatchesShowplan(string sql)
    {
        var cs = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(cs).ReadAsync();
        var parsed = SqlScriptParser.ParseText("oracle.sql", sql);
        Assert.False(parsed.HasErrors);
        var select = Assert.IsType<Microsoft.SqlServer.TransactSql.ScriptDom.SelectStatement>(
            ((Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript)parsed.Fragment!).Batches[0].Statements[0]);
        var ctx = CostModelContext.From(catalog, statementMaxDop: 4);
        var result = CascadesEngine.Optimize(select, catalog, CardinalityModelOptions.New(170), ctx);
        Assert.True(result.Plan is not null, $"Declined: {result.UnmodeledReason}");

        var plan = await GetPlanAsync(cs, sql);
        var serverLoops = plan.Descendants(Ns + "RelOp").First(o => o.Attribute("PhysicalOp")!.Value == "Nested Loops");
        var serverChildren = serverLoops.Elements().Where(e => e.Name != Ns + "OutputList").SelectMany(e => e.Elements(Ns + "RelOp")).ToList();
        Assert.Equal(2, serverChildren.Count);

        var nl = Flatten(result.Plan!).First(n => n.Kind == PhysicalOperatorKind.NestedLoopsJoin);
        var serverParallel = serverLoops.Attribute("Parallel")!.Value is "1" or "true";
        Assert.Equal(serverParallel, nl.IsParallel);
        Assert.Equal(serverChildren[0].Attribute("PhysicalOp")!.Value == "Parallelism", nl.Children[0].Kind == PhysicalOperatorKind.ParallelExchange);
        Assert.Equal(serverParallel, nl.Children[1].IsParallel);
    }

    private static IEnumerable<PhysicalPlanNode> Flatten(PhysicalPlanNode node)
    {
        yield return node;
        foreach (var child in node.Children)
        {
            foreach (var d in Flatten(child))
            {
                yield return d;
            }
        }
    }
}
