using System.Globalization;
using System.Xml.Linq;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.TypeInference;
using SilentScan.Verify;
using SilentScan.Verify.Deployment;
using static SilentScan.Tests.Integration.ShowplanCostOracle;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class HashAggregateCostFormulaOracleTests : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private readonly string _databaseName = $"{nameof(HashAggregateCostFormulaOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);
        await new DatabaseProvisioner(Options).SetCompatibilityLevelAsync(_databaseName, 170);
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.A (Id INT NOT NULL PRIMARY KEY, K INT NOT NULL, K2 INT NOT NULL, Big BIGINT NOT NULL, N INT NULL, S VARCHAR(40) NOT NULL, Pad CHAR(20) NOT NULL DEFAULT ('x'), D DATETIME NOT NULL DEFAULT GETDATE(), Dec9 DECIMAL(9,2) NOT NULL DEFAULT 1, U UNIQUEIDENTIFIER NOT NULL DEFAULT NEWID(), SM SMALLINT NOT NULL DEFAULT 1, F FLOAT NOT NULL DEFAULT 1);
            GO
            WITH N AS (SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT INTO dbo.A (Id, K, K2, Big, N, S) SELECT n, n % 200, n % 7, n, CASE WHEN n % 3 = 0 THEN NULL ELSE n END, REPLICATE('a', n % 40) FROM N;
            GO
            UPDATE STATISTICS dbo.A WITH FULLSCAN;
            """,
            _databaseName);
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    private const string Row = "MAXDOP 1, USE HINT('DISALLOW_BATCH_MODE')";
    private const string Par = "MAXDOP 4, USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE', 'DISALLOW_BATCH_MODE')";

    private static readonly SqlType Int = new(SqlTypeCategory.Int);
    private static readonly SqlType BigInt = new(SqlTypeCategory.BigInt);
    private static readonly SqlType Dec38 = new(SqlTypeCategory.Decimal, Precision: 38, Scale: 2);
    private static readonly SqlType VarChar40 = new(SqlTypeCategory.VarChar, 40);
    private static readonly SqlType Char20 = new(SqlTypeCategory.Char, 20);

    private static string Q(string keys, string aggregates, string options) =>
        $"SELECT {keys}, {aggregates} FROM dbo.A GROUP BY {keys} OPTION (HASH GROUP, {options})";

    public static TheoryData<string> ScenarioLabels => new(Scenarios.Keys);

    private static readonly Dictionary<string, (string Sql, string Keys, SqlType[] Aggregates)> Scenarios = new()
    {
        ["count star"] = (Q("K", "COUNT(*) c", Row), "K", [Int]),
        ["sum int"] = (Q("K", "SUM(K2) c", Row), "K", [Int]),
        ["sum bigint"] = (Q("K", "SUM(Big) c", Row), "K", [BigInt]),
        ["avg int"] = (Q("K", "AVG(K2) c", Row), "K", [Int, Int]),
        ["avg bigint"] = (Q("K", "AVG(Big) c", Row), "K", [BigInt, BigInt]),
        ["sum decimal widens"] = (Q("K", "SUM(Dec9) c", Row), "K", [Dec38]),
        ["max varchar hashed to binary"] = (Q("K", "MAX(S) c", Row), "K", [VarChar40]),
        ["max char"] = (Q("K", "MAX(Pad) c", Row), "K", [Char20]),
        ["min datetime"] = (Q("K", "MIN(D) c", Row), "K", [new SqlType(SqlTypeCategory.DateTime)]),
        ["min guid"] = (Q("K", "MIN(U) c", Row), "K", [new SqlType(SqlTypeCategory.UniqueIdentifier)]),
        ["two aggregates"] = (Q("K", "SUM(K2) a, MAX(S) b", Row), "K", [Int, VarChar40]),
        ["two keys"] = (Q("K, K2", "COUNT(*) c", Row), "K,K2", [Int]),
        ["bigint key"] = (Q("Big", "COUNT(*) c", Row), "Big", [Int]),
        ["nullable key"] = (Q("N", "COUNT(*) c", Row), "N", [Int]),
        ["smallint key"] = (Q("SM", "COUNT(*) c", Row), "SM", [Int]),
        ["varchar key"] = (Q("S", "COUNT(*) c", Row), "S", [Int]),
        ["char and int keys"] = (Q("Pad, K", "COUNT(*) c", Row), "Pad,K", [Int]),
        ["datetime key"] = (Q("D", "COUNT(*) c", Row), "D", [Int]),
        ["guid key"] = (Q("U", "COUNT(*) c", Row), "U", [Int]),
        ["three keys"] = (Q("K, K2, Big", "COUNT(*) c", Row), "K,K2,Big", [Int]),
        ["parallel sum bigint"] = (Q("K", "SUM(Big) c", Par), "K", [BigInt]),
        ["parallel count star"] = (Q("K", "COUNT(*) c", Par), "K", [Int]),
        ["parallel two keys"] = (Q("K, K2", "COUNT(*) c", Par), "K,K2", [Int]),
    };

    [Theory]
    [MemberData(nameof(ScenarioLabels))]
    public async Task HashAggregateLocalCost_MatchesShowplan(string label)
    {
        var (sql, keys, aggregates) = Scenarios[label];
        var cs = Options.BuildConnectionString(_databaseName);
        await AssertMatchesAsync(cs, label, sql, keys, aggregates, 170);
    }

    [Fact]
    public async Task HashAggregateWithoutAggregateExpressions_HasNoAggregateCpu()
    {
        var cs = Options.BuildConnectionString(_databaseName);
        await AssertMatchesAsync(
            cs,
            "distinct keys",
            $"SELECT K FROM dbo.A GROUP BY K OPTION (HASH GROUP, {Row})",
            "K",
            [],
            170);
    }

    [Fact]
    public async Task HashAggregateBelowCompat170_DoesNotDivideAggregateExpressionCpuByDop()
    {
        var cs = Options.BuildConnectionString(_databaseName);
        await new DatabaseProvisioner(Options).SetCompatibilityLevelAsync(_databaseName, 160);
        try
        {
            await AssertMatchesAsync(cs, "compat 160", Q("K", "SUM(Big) c", Par), "K", [BigInt], 160);
        }
        finally
        {
            await new DatabaseProvisioner(Options).SetCompatibilityLevelAsync(_databaseName, 170);
        }
    }

    [Theory]
    [InlineData(500_000_000)]
    [InlineData(2_000_000_000)]
    [InlineData(5_000_000_000)]
    public async Task HashAggregateSpill_SingleLevel_MatchesShowplan(long rows)
    {
        var cs = Options.BuildConnectionString(_databaseName);
        var sql = Q("Big, K, K2", "COUNT(*) c", Row);
        await GetPlanAsync(cs, sql);
        await ExecuteAsync(cs, $"UPDATE STATISTICS dbo.A WITH ROWCOUNT = {rows}, PAGECOUNT = {rows / 300};");
        var plan = await GetPlanAsync(cs, sql);
        Assert.True(D(HashAggregateOp(plan), "EstimateIO") > 0.0);
        await AssertMatchesAsync(cs, "spill", sql, "Big,K,K2", [Int], 170);
    }

    [Theory]
    [InlineData(5_000_000_000)]
    [InlineData(900_000_000_000)]
    public async Task HashAggregateSpill_MultipleLevels_MatchesShowplan(long rows)
    {
        var cs = Options.BuildConnectionString(_databaseName);
        var sql = Q("Big, K, K2, U, D, F", "COUNT(*) c", Row);
        await GetPlanAsync(cs, sql);
        await ExecuteAsync(cs, $"UPDATE STATISTICS dbo.A WITH ROWCOUNT = {rows}, PAGECOUNT = {rows / 300};");
        var plan = await GetPlanAsync(cs, sql);
        Assert.True(D(HashAggregateOp(plan), "EstimateIO") > 0.0);
        await AssertMatchesAsync(cs, "multi level spill", sql, "Big,K,K2,U,D,F", [Int], 170);
    }

    private static async Task AssertMatchesAsync(string cs, string label, string sql, string groupKeys, SqlType[] aggregates, int compat)
    {
        var plan = await GetPlanAsync(cs, sql);
        var agg = HashAggregateOp(plan);
        var input = agg.Element(Ns + "Hash")!.Elements(Ns + "RelOp").Single();
        var hw = plan.Descendants(Ns + "OptimizerHardwareDependentProperties").Single();
        var dop = int.Parse(hw.Attribute("EstimatedAvailableDegreeOfParallelism")!.Value, CultureInfo.InvariantCulture);
        var memoryKb = double.Parse(hw.Attribute("EstimatedAvailableMemoryGrant")!.Value, CultureInfo.InvariantCulture);
        var parallel = (string?)agg.Attribute("Parallel") == "1";
        var batch = (string?)agg.Attribute("EstimatedExecutionMode") == "Batch";
        var keys = groupKeys.Split(',');
        var keyColumns = await KeyColumnsAsync(cs, TableOf(input), keys);
        var hashed = aggregates.Select(a => RecordColumn.FromHashed(a)!.Value).ToList();
        var childColumns = await OutputRecordColumnsAsync(cs, input);
        var record = HashRecordWidth.ForAggregate(hashed, childColumns);
        var ctx = (parallel ? CostModelContext.Serial(compat) with { EffectiveDop = dop } : CostModelContext.Serial(compat)) with
        {
            AvailableMemoryBytes = memoryKb * 1024.0,
            HighEndMachine = await HighEndMachineAsync(cs),
        };

        var cost = OperatorCostModel.CostHashAggregate(
            OperatorCost.Zero,
            D(input, "EstimateRows"),
            D(agg, "EstimateRows"),
            ctx,
            new HashAggregateOptions(
                GroupKeyColumns: keys.Length,
                HasAggregateExpressions: aggregates.Length > 0,
                BatchMode: batch,
                FastHash: HashKeyTypes.IsFastHash(keyColumns),
                GroupDistinct: D(agg, "EstimateRows"),
                RecordWidth: record.Width,
                RecordKeyBytes: record.KeyBytes));

        AssertClose($"{label} cpu", cost.CpuCost, D(agg, "EstimateCPU"));
        AssertClose($"{label} io", cost.IoCost, D(agg, "EstimateIO"));
    }

    private static XElement HashAggregateOp(XDocument plan) =>
        plan.Descendants(Ns + "RelOp").Single(e => (string?)e.Attribute("PhysicalOp") == "Hash Match" && (string?)e.Attribute("LogicalOp") == "Aggregate");
}
