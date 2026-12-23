using Microsoft.Data.SqlClient;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Ir;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;
using static SilentScan.Tests.Integration.ShowplanCostOracle;
using System.Globalization;
using System.Xml.Linq;

namespace SilentScan.Tests.Integration;

public sealed class MergeJoinExchangeCostDatabase : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    public string Name { get; } = $"{nameof(MergeJoinCostOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(Name);
        await new DatabaseProvisioner(Options).SetCompatibilityLevelAsync(Name, 170);
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.A (Id INT NOT NULL PRIMARY KEY CLUSTERED, K INT NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x', INDEX IX_A_K (K) INCLUDE (Pad));
            GO
            CREATE TABLE dbo.B (Id INT NOT NULL PRIMARY KEY CLUSTERED, K INT NOT NULL, Pad CHAR(100) NOT NULL DEFAULT 'x', INDEX IX_B_K (K) INCLUDE (Pad));
            GO
            CREATE TABLE dbo.S (Id INT NOT NULL PRIMARY KEY CLUSTERED, K INT NOT NULL);
            GO
            WITH N AS (SELECT TOP (4000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects a CROSS JOIN sys.all_objects b) INSERT dbo.A(Id, K) SELECT n, n % 200 FROM N;
            GO
            WITH N AS (SELECT TOP (30000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects a CROSS JOIN sys.all_objects b) INSERT dbo.B(Id, K) SELECT n, n % 300 FROM N;
            GO
            WITH N AS (SELECT TOP (20) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) n FROM sys.all_objects) INSERT dbo.S(Id, K) SELECT n, n FROM N;
            GO
            UPDATE STATISTICS dbo.A WITH FULLSCAN;
            UPDATE STATISTICS dbo.B WITH FULLSCAN;
            UPDATE STATISTICS dbo.S WITH FULLSCAN;
            """,
            Name);
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(Name);
}

[Trait("Category", "Oracle")]
public sealed class MergeJoinCostOracleTests(MergeJoinExchangeCostDatabase database) : IClassFixture<MergeJoinExchangeCostDatabase>
{
    private const string Hints = "OPTION (MERGE JOIN, FORCE ORDER, MAXDOP 1)";

    private const string Unordered = "OPTION (MERGE JOIN, MAXDOP 1)";

    private const string Parallel = "MAXDOP 4, USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE')";

    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    public static TheoryData<string, string, string, string> Plain => new()
    {
        { "one to many", $"SELECT a.Id, b.Id FROM dbo.A a JOIN dbo.B b ON a.Id = b.K {Hints}", "Id", "K" },
        { "many to many", $"SELECT a.Id, b.Id FROM dbo.A a JOIN dbo.B b ON a.K = b.K {Hints}", "K", "K" },
        { "left outer", $"SELECT a.Id, b.Id FROM dbo.A a LEFT JOIN dbo.B b ON a.K = b.K {Hints}", "K", "K" },
        { "right outer", $"SELECT a.Id, b.Id FROM dbo.A a RIGHT JOIN dbo.B b ON a.K = b.K {Hints}", "K", "K" },
        { "full outer", $"SELECT a.Id, b.Id FROM dbo.A a FULL JOIN dbo.B b ON a.K = b.K {Hints}", "K", "K" },
        { "semi", $"SELECT a.Id FROM dbo.A a WHERE EXISTS (SELECT 1 FROM dbo.B b WHERE b.K = a.K) {Hints}", "K", "K" },
        { "anti semi", $"SELECT a.Id FROM dbo.A a WHERE NOT EXISTS (SELECT 1 FROM dbo.B b WHERE b.K = a.K) {Unordered}", "K", "K" },
    };

    [Theory]
    [MemberData(nameof(Plain))]
    public async Task MergeJoinOperator_MatchesShowplan(string label, string sql, string leftKey, string rightKey)
    {
        var cs = Options.BuildConnectionString(database.Name);
        var merge = MergeOf(await GetPlanAsync(cs, sql));
        var inputs = InputsOf(merge);
        var cost = await CostAsync(cs, merge, inputs, leftKey, rightKey, hasResidual: false, withoutResidual: null);

        Compare(label, cost, merge, inputs);
    }

    public static TheoryData<string, string, string> Residual => new()
    {
        {
            "inner residual",
            $"SELECT a.Id, b.Id FROM dbo.A a JOIN dbo.B b ON a.K = b.K AND a.Id < b.Id {Hints}",
            $"SELECT a.Id, b.Id FROM dbo.A a JOIN dbo.B b ON a.K = b.K {Hints}"
        },
        {
            "left outer residual",
            $"SELECT a.Id, b.Id FROM dbo.A a LEFT JOIN dbo.B b ON a.K = b.K AND a.Id < b.Id {Hints}",
            $"SELECT a.Id, b.Id FROM dbo.A a LEFT JOIN dbo.B b ON a.K = b.K {Hints}"
        },
        {
            "semi residual",
            $"SELECT a.Id FROM dbo.A a WHERE EXISTS (SELECT 1 FROM dbo.B b WHERE b.K = a.K AND a.Id < b.Id) {Unordered}",
            $"SELECT a.Id FROM dbo.A a WHERE EXISTS (SELECT 1 FROM dbo.B b WHERE b.K = a.K) {Unordered}"
        },
        {
            "anti semi residual",
            $"SELECT a.Id FROM dbo.A a WHERE NOT EXISTS (SELECT 1 FROM dbo.B b WHERE b.K = a.K AND a.Id < b.Id) {Unordered}",
            $"SELECT a.Id FROM dbo.A a WHERE NOT EXISTS (SELECT 1 FROM dbo.B b WHERE b.K = a.K) {Unordered}"
        },
    };

    [Theory]
    [MemberData(nameof(Residual))]
    public async Task MergeJoinWithResidual_MatchesShowplan(string label, string sql, string keysOnlySql)
    {
        var cs = Options.BuildConnectionString(database.Name);
        var merge = MergeOf(await GetPlanAsync(cs, sql));
        var inputs = InputsOf(merge);
        var output = D(MergeOf(await GetPlanAsync(cs, keysOnlySql)), "EstimateRows");
        var logical = (string)merge.Attribute("LogicalOp")!;
        var leftAnti = logical == "Left Anti Semi Join" ? output : 0.0;
        var rightAnti = logical == "Right Anti Semi Join" ? output : 0.0;
        if (logical == "Left Outer Join")
        {
            var antiSql = $"SELECT a.Id FROM dbo.A a WHERE NOT EXISTS (SELECT 1 FROM dbo.B b WHERE b.K = a.K) {Unordered}";
            leftAnti = D(MergeOf(await GetPlanAsync(cs, antiSql)), "EstimateRows");
        }

        var estimate = new JoinWithoutResidualEstimate(output, leftAnti, rightAnti);
        var cost = await CostAsync(cs, merge, inputs, "K", "K", hasResidual: true, estimate);

        Compare(label, cost, merge, inputs);
    }

    public static TheoryData<string, string> Exchanges => new()
    {
        { "gather preserving order", "SELECT b.Id, b.Pad FROM dbo.B b WITH (INDEX(1)) ORDER BY b.K, b.Id OPTION (MAXDOP 4, QUERYTRACEON 8649)" },
        { "repartition for aggregate", $"SELECT b.K, COUNT(*) FROM dbo.B b GROUP BY b.K OPTION (HASH GROUP, {Parallel})" },
        { "repartition for join", $"SELECT a.Id, b.Id FROM dbo.A a JOIN dbo.B b ON a.K = b.K OPTION (HASH JOIN, FORCE ORDER, {Parallel})" },
        { "small build side", $"SELECT s.Id, b.Id FROM dbo.S s JOIN dbo.B b ON s.K = b.K OPTION (HASH JOIN, FORCE ORDER, {Parallel})" },
    };

    [Theory]
    [MemberData(nameof(Exchanges))]
    public async Task ExchangeOperators_MatchShowplan(string label, string sql)
    {
        var cs = Options.BuildConnectionString(database.Name);
        var plan = await GetPlanAsync(cs, sql);
        var dop = int.Parse(
            plan.Descendants(Ns + "OptimizerHardwareDependentProperties").Single().Attribute("EstimatedAvailableDegreeOfParallelism")!.Value,
            CultureInfo.InvariantCulture);
        var exchanges = plan.Descendants(Ns + "RelOp").Where(e => (string?)e.Attribute("PhysicalOp") == "Parallelism").ToList();
        Assert.NotEmpty(exchanges);
        foreach (var exchange in exchanges)
        {
            var body = exchange.Element(Ns + "Parallelism")!;
            var child = body.Element(Ns + "RelOp")!;
            var keys = body.Element(Ns + "PartitionColumns")?.Elements(Ns + "ColumnReference").ToList() ?? [];
            var columns = new List<RecordColumn>();
            foreach (var key in keys)
            {
                var table = ((string)key.Attribute("Table")!).Trim('[', ']');
                var types = await KeyColumnsAsync(cs, table, [(string)key.Attribute("Column")!]);
                columns.Add(RecordColumn.From(types[0].Type)!.Value);
            }

            var broadcast = (string?)body.Attribute("PartitioningType") == "Broadcast";
            var rows = D(child, "EstimateRows") * (broadcast ? dop : 1);
            var cost = OperatorCostModel.CostExchange(
                new OperatorCost(0.0, 0.0, D(child, "EstimatedTotalSubtreeCost")),
                rows,
                (int)D(exchange, "AvgRowSize"),
                exchange.Element(Ns + "OutputList")!.Elements(Ns + "ColumnReference").Count(),
                dop,
                new ExchangeOptions(
                    IsOrderPreserving: body.Element(Ns + "OrderBy") is not null,
                    HashKeyBytes: columns.Count == 0 ? 0.0 : HashRecordWidth.MeasureKeys(columns).AverageBytes,
                    HashKeyColumns: columns.Count,
                    CompatibilityLevel: 170));

            var name = $"{label} {(string?)exchange.Attribute("LogicalOp")}";
            AssertClose($"{name} cpu", cost.CpuCost, D(exchange, "EstimateCPU"));
            AssertClose($"{name} io", cost.IoCost, D(exchange, "EstimateIO"));
            AssertClose($"{name} subtree", cost.SubtreeCost, D(exchange, "EstimatedTotalSubtreeCost"));
        }
    }

    private static XElement MergeOf(XDocument plan) =>
        plan.Descendants(Ns + "RelOp").Single(e => (string?)e.Attribute("PhysicalOp") == "Merge Join");

    private static List<XElement> InputsOf(XElement merge) => merge.Element(Ns + "Merge")!.Elements(Ns + "RelOp").ToList();

    private static void Compare(string label, OperatorCost cost, XElement merge, List<XElement> inputs)
    {
        Assert.Equal(2, inputs.Count);
        AssertClose($"{label} cpu", cost.CpuCost, D(merge, "EstimateCPU"));
        AssertClose($"{label} io", cost.IoCost, D(merge, "EstimateIO"));
        AssertClose($"{label} subtree", cost.SubtreeCost, D(merge, "EstimatedTotalSubtreeCost"));
    }

    private static async Task<OperatorCost> CostAsync(
        string connectionString,
        XElement merge,
        List<XElement> inputs,
        string leftKey,
        string rightKey,
        bool hasResidual,
        JoinWithoutResidualEstimate? withoutResidual)
    {
        var leftDistinct = await DistinctAsync(connectionString, TableOf(inputs[0]), leftKey);
        var rightDistinct = await DistinctAsync(connectionString, TableOf(inputs[1]), rightKey);
        var kind = (string)merge.Attribute("LogicalOp")! switch
        {
            "Inner Join" => JoinKind.Inner,
            "Left Outer Join" => JoinKind.LeftOuter,
            "Right Outer Join" => JoinKind.RightOuter,
            "Full Outer Join" => JoinKind.FullOuter,
            "Left Semi Join" => JoinKind.LeftSemi,
            "Right Semi Join" => JoinKind.RightSemi,
            "Left Anti Semi Join" => JoinKind.LeftAntiSemi,
            "Right Anti Semi Join" => JoinKind.RightAntiSemi,
            var other => throw new InvalidOperationException(other),
        };

        return OperatorCostModel.CostMergeJoin(
            new JoinChildInput(new OperatorCost(0.0, 0.0, D(inputs[0], "EstimatedTotalSubtreeCost")), D(inputs[0], "EstimateRows"), (int)D(inputs[0], "AvgRowSize")),
            new JoinChildInput(new OperatorCost(0.0, 0.0, D(inputs[1], "EstimatedTotalSubtreeCost")), D(inputs[1], "EstimateRows"), (int)D(inputs[1], "AvgRowSize")),
            D(merge, "EstimateRows"),
            CostModelContext.Serial(170),
            new MergeJoinOptions(
                kind,
                (string?)merge.Element(Ns + "Merge")!.Attribute("ManyToMany") == "1",
                leftDistinct,
                rightDistinct,
                HasResidual: hasResidual,
                WithoutResidual: withoutResidual));
    }

    private static async Task<double> DistinctAsync(string connectionString, string table, string column)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT COUNT_BIG(DISTINCT [{column}]) FROM dbo.[{table}]";
        return Convert.ToDouble(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }
}
