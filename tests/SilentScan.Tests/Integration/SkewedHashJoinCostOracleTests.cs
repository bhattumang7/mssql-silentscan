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
public sealed class SkewedHashJoinCostOracleTests : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private readonly string _databaseName = $"{nameof(SkewedHashJoinCostOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);
        await new DatabaseProvisioner(Options).SetCompatibilityLevelAsync(_databaseName, 170);
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.SkewA (
                Id INT NOT NULL PRIMARY KEY CLUSTERED,
                K INT NOT NULL,
                Pad CHAR(100) NOT NULL DEFAULT 'x'
            );
            GO
            CREATE TABLE dbo.SkewB (
                Id INT NOT NULL PRIMARY KEY CLUSTERED,
                K INT NOT NULL,
                Pad CHAR(100) NOT NULL DEFAULT 'x'
            );
            GO
            WITH N AS (
                SELECT TOP (2000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT INTO dbo.SkewA (Id, K)
            SELECT n, CASE WHEN n <= 1000 THEN 1 ELSE n END FROM N;
            GO
            WITH N AS (
                SELECT TOP (2000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n
                FROM sys.all_objects a CROSS JOIN sys.all_objects b
            )
            INSERT INTO dbo.SkewB (Id, K)
            SELECT n, CASE WHEN n <= 1000 THEN 1 ELSE n END FROM N;
            GO
            CREATE STATISTICS S_SkewA_K ON dbo.SkewA (K) WITH FULLSCAN;
            CREATE STATISTICS S_SkewB_K ON dbo.SkewB (K) WITH FULLSCAN;
            GO
            """,
            Options.BuildConnectionString(_databaseName));
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    [Theory]
    [InlineData(1)]
    [InlineData(4)]
    public async Task SkewedHashJoin_MatchesShowplanCpuCost(int maxDop)
    {
        var sql = $"SELECT a.Id, b.Id FROM dbo.SkewA a JOIN dbo.SkewB b ON a.K = b.K OPTION (MAXDOP {maxDop}, HASH JOIN)";
        var cs = Options.BuildConnectionString(_databaseName);
        var catalog = await new LiveCatalogReader(cs).ReadAsync();
        var parsed = SqlScriptParser.ParseText("oracle.sql", sql);
        Assert.False(parsed.HasErrors);
        var select = Assert.IsType<Microsoft.SqlServer.TransactSql.ScriptDom.SelectStatement>(
            ((Microsoft.SqlServer.TransactSql.ScriptDom.TSqlScript)parsed.Fragment!).Batches[0].Statements[0]);
        var ctx = CostModelContext.From(catalog, statementMaxDop: maxDop) with { CostThresholdForParallelism = 0 };
        var result = CascadesEngine.Optimize(select, catalog, CardinalityModelOptions.New(170), ctx);
        Assert.NotNull(result.Plan);

        var plan = await GetPlanAsync(cs, sql);
        var serverHash = plan.Descendants(Ns + "RelOp").First(o => o.Attribute("PhysicalOp")!.Value == "Hash Match");
        var silentHash = Flatten(result.Plan!).First(n => n.Kind == PhysicalOperatorKind.HashJoin);
        AssertClose("hash cpu", silentHash.Cost.CpuCost, D(serverHash, "EstimateCPU"));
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
