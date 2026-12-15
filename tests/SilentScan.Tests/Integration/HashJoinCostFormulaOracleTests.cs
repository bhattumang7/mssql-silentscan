using System.Globalization;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.TypeInference;
using SilentScan.Verify;
using SilentScan.Verify.Deployment;
using static SilentScan.Tests.Integration.ShowplanCostOracle;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed class HashJoinCostFormulaOracleTests : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private readonly string _databaseName = $"{nameof(HashJoinCostFormulaOracleTests)}_{Guid.NewGuid():N}";

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);
        await new DatabaseProvisioner(Options).SetCompatibilityLevelAsync(_databaseName, 170);
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.A (Id INT NOT NULL PRIMARY KEY, K INT NOT NULL, K2 INT NOT NULL, Big BIGINT NOT NULL, N INT NULL, S VARCHAR(40) NOT NULL, Pad CHAR(20) NOT NULL DEFAULT ('x'));
            GO
            CREATE TABLE dbo.B (Id INT NOT NULL PRIMARY KEY, K INT NOT NULL, K2 INT NOT NULL, Big BIGINT NOT NULL, N INT NULL, S VARCHAR(40) NOT NULL, Pad CHAR(20) NOT NULL DEFAULT ('x'));
            GO
            CREATE TABLE dbo.H (Id INT NOT NULL PRIMARY KEY, K INT NOT NULL, Big BIGINT NOT NULL);
            GO
            WITH N AS (SELECT TOP (20000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT INTO dbo.A (Id, K, K2, Big, N, S) SELECT n, n % 200, n % 7, n, CASE WHEN n % 3 = 0 THEN NULL ELSE n END, REPLICATE('a', n % 40) FROM N;
            GO
            WITH N AS (SELECT TOP (30000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT INTO dbo.B (Id, K, K2, Big, N, S) SELECT n, n % 300, n % 11, n, CASE WHEN n % 5 = 0 THEN NULL ELSE n END, REPLICATE('b', n % 30) FROM N;
            GO
            WITH N AS (SELECT TOP (30000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT INTO dbo.H (Id, K, Big) SELECT n, 1000000 + n, 1000000 + n FROM N;
            GO
            UPDATE STATISTICS dbo.A WITH FULLSCAN;
            UPDATE STATISTICS dbo.B WITH FULLSCAN;
            UPDATE STATISTICS dbo.H WITH FULLSCAN;
            """,
            _databaseName);
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    private const string Row = "MAXDOP 1";
    private const string Par = "MAXDOP 4, USE HINT('ENABLE_PARALLEL_PLAN_PREFERENCE')";

    private static string Q(string select, string join, string keys, string options) =>
        $"SELECT {select} FROM dbo.A a {join} dbo.B b ON {keys} OPTION (HASH JOIN, FORCE ORDER, {options})";

    public static TheoryData<string, string, string, string, bool> Scenarios => new()
    {
        { "unique int key", Q("a.Id, b.Id", "JOIN", "a.Id = b.Id", Row), "Id", "Id", true },
        { "unique int key with wide variable column", Q("a.Id, b.Id, a.S, a.Pad", "JOIN", "a.Id = b.Id", Row), "Id", "Id", true },
        { "nullable int key is not fast", Q("a.Id, b.Id", "JOIN", "a.N = b.N", Row), "N", "N", false },
        { "unique int key with extra width", Q("a.Id, b.Id, a.K, a.K2, a.Pad", "JOIN", "a.Id = b.Id", Row), "Id", "Id", true },
        { "many-to-many int key", Q("a.Id, b.Id", "JOIN", "a.K = b.K", Row), "K", "K", false },
        { "bigint key is not fast", Q("a.Id, b.Id", "JOIN", "a.Big = b.Big", Row), "Big", "Big", false },
        { "two int keys", Q("a.Id, b.Id", "JOIN", "a.Id = b.Id AND a.K2 = b.K2", Row), "Id,K2", "Id,K2", true },
        { "three int keys", Q("a.Id, b.Id", "JOIN", "a.Id = b.Id AND a.K2 = b.K2 AND a.K = b.K", Row), "Id,K2,K", "Id,K2,K", true },
        { "left outer", Q("a.Id, b.Id", "LEFT JOIN", "a.Id = b.Id", Row), "Id", "Id", true },
        { "right outer", Q("a.Id, b.Id", "RIGHT JOIN", "a.Id = b.Id", Row), "Id", "Id", true },
        { "full outer", Q("a.Id, b.Id", "FULL JOIN", "a.Id = b.Id", Row), "Id", "Id", true },
        { "left outer many-to-many", Q("a.Id, b.Id", "LEFT JOIN", "a.K = b.K", Row), "K", "K", false },
        { "parallel unique int key", Q("a.Id, b.Id, a.K", "JOIN", "a.Id = b.Id", Par), "Id", "Id", true },
        { "parallel many-to-many", Q("a.Id, b.Id", "JOIN", "a.K = b.K", Par), "K", "K", false },
        { "parallel bigint key", Q("a.Id, b.Id", "JOIN", "a.Big = b.Big", Par), "Big", "Big", false },
    };

    [Theory]
    [MemberData(nameof(Scenarios))]
    public async Task HashJoinLocalCost_MatchesShowplan(string label, string sql, string leftKeys, string rightKeys, bool buildKeysUnique)
    {
        var cs = Options.BuildConnectionString(_databaseName);
        await AssertMatchesAsync(cs, label, sql, leftKeys, rightKeys, buildKeysUnique);
    }

    [Fact]
    public async Task HashJoinBuildKeyDuplicatesBeyondBuckets_ChainAndMatchCostMatchShowplan()
    {
        var cs = Options.BuildConnectionString(_databaseName);
        await ExecuteAsync(cs, "UPDATE STATISTICS dbo.A WITH ROWCOUNT = 30000000, PAGECOUNT = 100000; UPDATE STATISTICS dbo.H WITH ROWCOUNT = 40000000, PAGECOUNT = 150000;");
        await AssertMatchesAsync(
            cs,
            "chain",
            "SELECT a.Id, h.Id FROM dbo.A a JOIN dbo.H h ON a.K = h.K OPTION (HASH JOIN, FORCE ORDER, MAXDOP 1, USE HINT('DISALLOW_BATCH_MODE'))",
            "K",
            "K",
            false);
    }

    [Theory]
    [InlineData(30_000_000, 40_000_000)]
    [InlineData(20_000_000, 40_000_000)]
    [InlineData(10_000_000, 10_000_000)]
    [InlineData(1_000_000_000, 40_000_000)]
    public async Task HashJoinSpill_MatchesShowplan(long buildRows, long probeRows)
    {
        var cs = Options.BuildConnectionString(_databaseName);
        await ExecuteAsync(cs, $"UPDATE STATISTICS dbo.A WITH ROWCOUNT = {buildRows}, PAGECOUNT = 100000; UPDATE STATISTICS dbo.B WITH ROWCOUNT = {probeRows}, PAGECOUNT = 150000;");
        var sql = "SELECT a.Id, b.Id, a.K FROM dbo.A a JOIN dbo.B b ON a.Id = b.Id OPTION (HASH JOIN, FORCE ORDER, MAXDOP 1, USE HINT('DISALLOW_BATCH_MODE'))";
        var plan = await GetPlanAsync(cs, sql);
        var hash = HashOp(plan);
        Assert.True(D(hash, "EstimateIO") > 0.0);
        await AssertMatchesAsync(cs, "spill", sql, "Id", "Id", true);
    }

    public static TheoryData<string, string> KeyTypes => new()
    {
        { "int", "ci" },
        { "bigint", "cbig" },
        { "smallint", "csm" },
        { "tinyint", "cti" },
        { "bit", "cbit" },
        { "char(1)", "cc1" },
        { "char(5)", "cc5" },
        { "varchar(20)", "cv" },
        { "nullable int", "cnull" },
        { "nvarchar(10)", "cn" },
        { "date", "cdate" },
        { "datetime", "cdt" },
        { "smalldatetime", "csdt" },
        { "decimal(9,2)", "cdec" },
        { "binary(4)", "cbin" },
        { "uniqueidentifier", "cguid" },
        { "real", "creal" },
        { "float", "cfloat" },
    };

    [Theory]
    [MemberData(nameof(KeyTypes))]
    public async Task HashJoinKeyTypeFastness_MatchesShowplan(string typeName, string column)
    {
        var cs = Options.BuildConnectionString(_databaseName);
        await ExecuteAsync(
            cs,
            """
            CREATE TABLE dbo.T1 (Id INT NOT NULL PRIMARY KEY, ci INT NOT NULL, cbig BIGINT NOT NULL, csm SMALLINT NOT NULL, cti TINYINT NOT NULL, cbit BIT NOT NULL, cc1 CHAR(1) NOT NULL, cc5 CHAR(5) NOT NULL, cv VARCHAR(20) NOT NULL, cn NVARCHAR(10) NOT NULL, cdate DATE NOT NULL, cdt DATETIME NOT NULL, csdt SMALLDATETIME NOT NULL, cdec DECIMAL(9,2) NOT NULL, cbin BINARY(4) NOT NULL, cguid UNIQUEIDENTIFIER NOT NULL, cnull INT NULL, creal REAL NOT NULL, cfloat FLOAT NOT NULL);
            CREATE TABLE dbo.T2 (Id INT NOT NULL PRIMARY KEY, ci INT NOT NULL, cbig BIGINT NOT NULL, csm SMALLINT NOT NULL, cti TINYINT NOT NULL, cbit BIT NOT NULL, cc1 CHAR(1) NOT NULL, cc5 CHAR(5) NOT NULL, cv VARCHAR(20) NOT NULL, cn NVARCHAR(10) NOT NULL, cdate DATE NOT NULL, cdt DATETIME NOT NULL, csdt SMALLDATETIME NOT NULL, cdec DECIMAL(9,2) NOT NULL, cbin BINARY(4) NOT NULL, cguid UNIQUEIDENTIFIER NOT NULL, cnull INT NULL, creal REAL NOT NULL, cfloat FLOAT NOT NULL);
            WITH N AS (SELECT TOP (3000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT INTO dbo.T1 SELECT n, n, n, n, n % 250, n % 2, CHAR(65 + n % 26), RIGHT(CAST(n + 100000 AS VARCHAR(10)), 5), CAST(n AS VARCHAR(20)), CAST(n AS NVARCHAR(10)), DATEADD(day, n, CAST('2000-01-01' AS DATE)), DATEADD(minute, n, CAST('2000-01-01' AS DATETIME)), DATEADD(minute, n, CAST('2000-01-01' AS SMALLDATETIME)), n, CAST(n AS BINARY(4)), NEWID(), n, n, n FROM N;
            WITH N AS (SELECT TOP (4000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects a CROSS JOIN sys.all_objects b)
            INSERT INTO dbo.T2 SELECT n, n, n, n, n % 250, n % 2, CHAR(65 + n % 26), RIGHT(CAST(n + 100000 AS VARCHAR(10)), 5), CAST(n AS VARCHAR(20)), CAST(n AS NVARCHAR(10)), DATEADD(day, n, CAST('2000-01-01' AS DATE)), DATEADD(minute, n, CAST('2000-01-01' AS DATETIME)), DATEADD(minute, n, CAST('2000-01-01' AS SMALLDATETIME)), n, CAST(n AS BINARY(4)), NEWID(), n, n, n FROM N;
            UPDATE STATISTICS dbo.T1 WITH FULLSCAN;
            UPDATE STATISTICS dbo.T2 WITH FULLSCAN;
            """);
        var sql = $"SELECT a.Id, b.Id FROM dbo.T1 a JOIN dbo.T2 b ON a.{column} = b.{column} OPTION (HASH JOIN, FORCE ORDER, MAXDOP 1)";
        await AssertMatchesAsync(cs, typeName, sql, column, column, false);
    }

    private static async Task AssertMatchesAsync(string cs, string label, string sql, string leftKeys, string rightKeys, bool buildKeysUnique)
    {
        var plan = await GetPlanAsync(cs, sql);
        var hash = HashOp(plan);
        var inputs = hash.Element(Ns + "Hash")!.Elements(Ns + "RelOp").Select(Unwrap).ToList();
        var kind = KindFromLogicalOp((string)hash.Attribute("LogicalOp")!);
        var hw = plan.Descendants(Ns + "OptimizerHardwareDependentProperties").Single();
        var dop = int.Parse(hw.Attribute("EstimatedAvailableDegreeOfParallelism")!.Value, CultureInfo.InvariantCulture);
        var memoryKb = double.Parse(hw.Attribute("EstimatedAvailableMemoryGrant")!.Value, CultureInfo.InvariantCulture);
        var parallel = (string?)hash.Attribute("Parallel") == "1";
        var batch = (string?)hash.Attribute("EstimatedExecutionMode") == "Batch";
        Assert.False(batch, $"{label}: plan is batch mode");
        var table = TableOf(inputs[0]);
        var distinct = buildKeysUnique ? D(inputs[0], "EstimateRows") : await DistinctAsync(cs, table, leftKeys.Split(','));
        var highEnd = await HighEndMachineAsync(cs);
        var keyColumns = await KeyColumnsAsync(cs, table, leftKeys.Split(','));
        var probeTable = TableOf(inputs[1]);
        var probeColumns = await KeyColumnsAsync(cs, probeTable, rightKeys.Split(','));
        var fast = HashKeyTypes.IsFastHash(keyColumns, probeColumns);
        var buildWidth = HashRecordWidth.Compute(await OutputRecordColumnsAsync(cs, inputs[0]));
        var probeWidth = HashRecordWidth.Compute(await OutputRecordColumnsAsync(cs, inputs[1]));

        var broadcast = inputs[0].Descendants(Ns + "RelOp").Prepend(inputs[0]).Any(e => (string?)e.Attribute("LogicalOp") == "Broadcast");
        var ctx = (parallel ? CostModelContext.Serial(170) with { EffectiveDop = dop } : CostModelContext.Serial(170)) with
        {
            AvailableMemoryBytes = memoryKb * 1024.0,
            HighEndMachine = highEnd,
        };

        var cost = OperatorCostModel.CostHashJoin(
            new JoinChildInput(OperatorCost.Zero, D(inputs[0], "EstimateRows"), (int)D(inputs[0], "AvgRowSize")),
            new JoinChildInput(OperatorCost.Zero, D(inputs[1], "EstimateRows"), (int)D(inputs[1], "AvgRowSize")),
            D(hash, "EstimateRows"),
            ctx,
            new HashJoinOptions(
                HashKeyColumns: leftKeys.Split(',').Length,
                Kind: kind,
                FastHash: fast,
                BuildKeysDistinct: buildKeysUnique,
                BuildDistinct: distinct,
                BuildRecordWidth: buildWidth,
                ProbeRecordWidth: probeWidth,
                BuildDistributionCount: broadcast ? 1 : null));

        AssertClose($"{label} cpu", cost.CpuCost, D(hash, "EstimateCPU"));
        AssertClose($"{label} io", cost.IoCost, D(hash, "EstimateIO"));
    }

    private static XElement HashOp(XDocument plan) =>
        plan.Descendants(Ns + "RelOp").Single(e => (string?)e.Attribute("PhysicalOp") == "Hash Match");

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

    private static async Task<double> DistinctAsync(string connectionString, string table, IReadOnlyList<string> columns)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"SELECT COUNT_BIG(*) FROM (SELECT DISTINCT {string.Join(", ", columns.Select(c => $"[{c}]"))} FROM dbo.[{table}]) d";
        return Convert.ToDouble(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }
}
