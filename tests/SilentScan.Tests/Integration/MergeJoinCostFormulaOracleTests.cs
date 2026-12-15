using System.Globalization;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Verify;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class MergeJoinCostFormulaOracleTests : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";

    private readonly string _databaseName = $"{nameof(MergeJoinCostFormulaOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);
        await new DatabaseProvisioner(Options).SetCompatibilityLevelAsync(_databaseName, 170);
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.A (Id INT NOT NULL PRIMARY KEY, K INT NOT NULL, Pad CHAR(20) NOT NULL DEFAULT ('x'));
            GO
            CREATE TABLE dbo.B (Id INT NOT NULL PRIMARY KEY, K INT NOT NULL, Pad CHAR(20) NOT NULL DEFAULT ('x'));
            GO
            CREATE TABLE dbo.G (Id INT NOT NULL PRIMARY KEY, K INT NOT NULL, Pad CHAR(20) NOT NULL DEFAULT ('x'));
            GO
            CREATE INDEX IX_G_K ON dbo.G (K) INCLUDE (Pad);
            GO
            CREATE INDEX IX_A_K ON dbo.A (K) INCLUDE (Pad);
            GO
            CREATE INDEX IX_B_K ON dbo.B (K) INCLUDE (Pad);
            GO
            WITH N AS (SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT INTO dbo.A (Id, K) SELECT n, n % 200 FROM N;
            GO
            WITH N AS (SELECT TOP (30000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT INTO dbo.B (Id, K) SELECT n, n % 300 FROM N;
            GO
            WITH N AS (SELECT TOP (30000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT INTO dbo.G (Id, K) SELECT n, n % 50 FROM N;
            GO
            UPDATE STATISTICS dbo.G WITH FULLSCAN;
            UPDATE STATISTICS dbo.A WITH FULLSCAN;
            UPDATE STATISTICS dbo.B WITH FULLSCAN;
            """,
            _databaseName);
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    public static TheoryData<string, string, string, string, int> Scenarios => new()
    {
        { "many-to-many inner", "SELECT a.Id, b.Id FROM dbo.A a JOIN dbo.B b ON a.K = b.K OPTION (MERGE JOIN, FORCE ORDER, MAXDOP 1)", "K", "K", 170 },
        { "left keys non-unique, right keys unique, gate on", "SELECT a.Id, b.Id FROM dbo.A a JOIN dbo.B b ON a.K = b.Id OPTION (MERGE JOIN, FORCE ORDER, MAXDOP 1)", "K", "Id", 170 },
        { "left keys non-unique, right keys unique, gate off", "SELECT a.Id, b.Id FROM dbo.A a JOIN dbo.B b ON a.K = b.Id OPTION (MERGE JOIN, FORCE ORDER, MAXDOP 1, USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_160'))", "K", "Id", 160 },
        { "one-to-many inner", "SELECT a.Id, b.Id FROM dbo.A a JOIN dbo.B b ON a.Id = b.K OPTION (MERGE JOIN, FORCE ORDER, MAXDOP 1)", "Id", "K", 170 },
        { "one-to-one inner", "SELECT a.Id, b.Id FROM dbo.A a JOIN dbo.B b ON a.Id = b.Id OPTION (MERGE JOIN, FORCE ORDER, MAXDOP 1)", "Id", "Id", 170 },
        { "many-to-many left outer", "SELECT a.Id, b.Id FROM dbo.A a LEFT JOIN dbo.B b ON a.K = b.K OPTION (MERGE JOIN, FORCE ORDER, MAXDOP 1)", "K", "K", 170 },
        { "many-to-many right outer", "SELECT a.Id, b.Id FROM dbo.A a RIGHT JOIN dbo.B b ON a.K = b.K OPTION (MERGE JOIN, FORCE ORDER, MAXDOP 1)", "K", "K", 170 },
        { "many-to-many full outer", "SELECT a.Id, b.Id FROM dbo.A a FULL JOIN dbo.B b ON a.K = b.K OPTION (MERGE JOIN, FORCE ORDER, MAXDOP 1)", "K", "K", 170 },
        { "one-to-many full outer", "SELECT a.Id, b.Id FROM dbo.A a FULL JOIN dbo.B b ON a.Id = b.K OPTION (MERGE JOIN, FORCE ORDER, MAXDOP 1)", "Id", "K", 170 },
        { "many-to-many parallel", "SELECT a.Id, b.Id FROM dbo.A a JOIN dbo.B b ON a.K = b.K OPTION (MERGE JOIN, FORCE ORDER, MAXDOP 4, USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE'))", "K", "K", 170 },
        { "many-to-many parallel, right group count binds", "SELECT a.Id, g.Id FROM dbo.A a JOIN dbo.G g ON a.K = g.K OPTION (MERGE JOIN, FORCE ORDER, MAXDOP 2, USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE'))", "K", "K", 170 },
        { "many-to-many parallel, left group count binds", "SELECT a.Id, g.Id FROM dbo.A a JOIN dbo.G g ON a.K = g.K OPTION (MERGE JOIN, FORCE ORDER, MAXDOP 6, USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE'))", "K", "K", 170 },
        { "one-to-one parallel", "SELECT a.Id, b.Id FROM dbo.A a JOIN dbo.B b ON a.Id = b.Id OPTION (MERGE JOIN, FORCE ORDER, MAXDOP 4, USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE'))", "Id", "Id", 170 },
    };

    [Theory]
    [MemberData(nameof(Scenarios))]
    public async Task MergeJoinLocalCost_MatchesShowplan(string label, string sql, string leftKey, string rightKey, int compat)
    {
        var cs = Options.BuildConnectionString(_databaseName);
        var plan = await GetPlanAsync(cs, sql);
        var merge = plan.Descendants(Ns + "RelOp").Single(e => (string?)e.Attribute("PhysicalOp") == "Merge Join");
        var inputs = merge.Element(Ns + "Merge")!.Elements(Ns + "RelOp").ToList();
        var kind = KindFromLogicalOp((string)merge.Attribute("LogicalOp")!);
        var leftDistinct = await DistinctAsync(cs, TableOf(inputs[0]), leftKey);
        var rightDistinct = await DistinctAsync(cs, TableOf(inputs[1]), rightKey);
        var dop = int.Parse(
            plan.Descendants(Ns + "OptimizerHardwareDependentProperties").Single().Attribute("EstimatedAvailableDegreeOfParallelism")!.Value,
            CultureInfo.InvariantCulture);
        var parallel = (string?)merge.Attribute("Parallel") == "1";
        var ctx = (parallel ? CostModelContext.Serial(compat) with { EffectiveDop = dop } : CostModelContext.Serial(compat));

        var cost = OperatorCostModel.CostMergeJoin(
            new JoinChildInput(OperatorCost.Zero, D(inputs[0], "EstimateRows"), (int)D(inputs[0], "AvgRowSize")),
            new JoinChildInput(OperatorCost.Zero, D(inputs[1], "EstimateRows"), (int)D(inputs[1], "AvgRowSize")),
            D(merge, "EstimateRows"),
            ctx,
            new MergeJoinOptions(kind, (string?)merge.Element(Ns + "Merge")!.Attribute("ManyToMany") == "1", leftDistinct, rightDistinct));

        AssertClose($"{label} cpu", cost.CpuCost, D(merge, "EstimateCPU"));
        AssertClose($"{label} io", cost.IoCost, D(merge, "EstimateIO"));
    }

    [Fact]
    public async Task MergeJoinWorktableSpill_MatchesShowplan_WhenRightDuplicatesExceedCachedPages()
    {
        var cs = Options.BuildConnectionString(_databaseName);
        await ExecuteAsync(cs, "UPDATE STATISTICS dbo.A WITH ROWCOUNT = 30000000, PAGECOUNT = 400000; UPDATE STATISTICS dbo.B WITH ROWCOUNT = 40000000, PAGECOUNT = 600000;");
        var plan = await GetPlanAsync(cs, "SELECT a.Pad, b.Pad FROM dbo.A a JOIN dbo.B b ON a.K = b.K OPTION (MERGE JOIN, FORCE ORDER, MAXDOP 1)");
        var merge = plan.Descendants(Ns + "RelOp").Single(e => (string?)e.Attribute("PhysicalOp") == "Merge Join");
        var inputs = merge.Element(Ns + "Merge")!.Elements(Ns + "RelOp").ToList();
        var cost = OperatorCostModel.CostMergeJoin(
            new JoinChildInput(OperatorCost.Zero, D(inputs[0], "EstimateRows"), (int)D(inputs[0], "AvgRowSize")),
            new JoinChildInput(OperatorCost.Zero, D(inputs[1], "EstimateRows"), (int)D(inputs[1], "AvgRowSize")),
            D(merge, "EstimateRows"),
            CostModelContext.Serial(170),
            new MergeJoinOptions(JoinKind.Inner, true, 200.0, 300.0));

        Assert.True(D(merge, "EstimateIO") > 0.0);
        AssertClose("spill io", cost.IoCost, D(merge, "EstimateIO"));
        AssertClose("spill cpu", cost.CpuCost, D(merge, "EstimateCPU"));
    }

    private static JoinKind KindFromLogicalOp(string logicalOp) => logicalOp switch
    {
        "Inner Join" => JoinKind.Inner,
        "Left Outer Join" => JoinKind.LeftOuter,
        "Right Outer Join" => JoinKind.RightOuter,
        "Full Outer Join" => JoinKind.FullOuter,
        "Left Semi Join" => JoinKind.LeftSemi,
        "Right Semi Join" => JoinKind.RightSemi,
        "Left Anti Semi Join" => JoinKind.LeftAntiSemi,
        "Right Anti Semi Join" => JoinKind.RightAntiSemi,
        _ => throw new InvalidOperationException(logicalOp),
    };

    private static string TableOf(XElement relOp) =>
        relOp.Descendants(Ns + "Object").First().Attribute("Table")!.Value.Trim('[', ']');

    private static double D(XElement e, string attribute) =>
        double.Parse((string)e.Attribute(attribute)!, CultureInfo.InvariantCulture);

    private static void AssertClose(string label, double actual, double expected)
    {
        var allowed = Math.Max(1e-6, expected * 1e-4);
        Assert.True(
            Math.Abs(actual - expected) <= allowed,
            $"{label}: SilentScan={actual:F7}, SQLServer={expected:F7}");
    }

    private static async Task<double> DistinctAsync(string connectionString, string table, string column)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT COUNT_BIG(DISTINCT [{column}]) FROM dbo.[{table}]";
        return Convert.ToDouble(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }

    private static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<XDocument> GetPlanAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using (var on = connection.CreateCommand())
        {
            on.CommandText = "SET SHOWPLAN_XML ON;";
            await on.ExecuteNonQueryAsync();
        }

        try
        {
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = sql;
            return XDocument.Parse((string)(await cmd.ExecuteScalarAsync())!);
        }
        finally
        {
            await using var off = connection.CreateCommand();
            off.CommandText = "SET SHOWPLAN_XML OFF;";
            await off.ExecuteNonQueryAsync();
        }
    }
}
