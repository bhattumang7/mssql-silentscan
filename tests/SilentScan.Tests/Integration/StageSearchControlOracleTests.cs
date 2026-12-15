using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Microsoft.Data.SqlClient;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SilentScan.Core.Optimizer.Cardinality;
using SilentScan.Core.Optimizer.Cascades;
using SilentScan.Core.Optimizer.Costing;
using SilentScan.Core.Optimizer.Engine;
using SilentScan.Core.Parsing;
using SilentScan.Live;
using SilentScan.Verify;
using SilentScan.Verify.Catalog;
using SilentScan.Verify.Deployment;

namespace SilentScan.Tests.Integration;

[Trait("Category", "Oracle")]
public sealed partial class StageSearchControlOracleTests : IAsyncLifetime
{
    private static readonly SqlServerOptions Options = SqlServerOptions.LocalDockerLatest;

    private readonly string _databaseName = $"{nameof(StageSearchControlOracleTests)}_{Guid.NewGuid():N}";

    private sealed record StageLine(int Stage, double Cost, int Tasks);

    private sealed record SearchTrace(IReadOnlyList<StageLine> Stages, int? TimeOutAbortTask);

    public async Task InitializeAsync()
    {
        await new DatabaseProvisioner(Options).CreateFreshAsync(_databaseName);
        await new ScriptDeployer(Options).DeployAsync(
            """
            CREATE TABLE dbo.Sa (Id INT NOT NULL PRIMARY KEY CLUSTERED, K INT NOT NULL, V INT NOT NULL);
            GO
            CREATE TABLE dbo.Sb (Id INT NOT NULL PRIMARY KEY CLUSTERED, K INT NOT NULL, V INT NOT NULL);
            GO
            CREATE TABLE dbo.Sc (Id INT NOT NULL PRIMARY KEY CLUSTERED, K INT NOT NULL, V INT NOT NULL);
            GO
            CREATE TABLE dbo.Sd (Id INT NOT NULL PRIMARY KEY CLUSTERED, K INT NOT NULL, V INT NOT NULL);
            GO
            CREATE TABLE dbo.Se (Id INT NOT NULL PRIMARY KEY CLUSTERED, K INT NOT NULL, V INT NOT NULL);
            GO
            WITH N AS (SELECT TOP (3000) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects x CROSS JOIN sys.all_objects y)
            INSERT INTO dbo.Sa (Id, K, V) SELECT n, n % 100, 1 FROM N;
            GO
            INSERT INTO dbo.Sb (Id, K, V) SELECT Id, K, V FROM dbo.Sa;
            INSERT INTO dbo.Sc (Id, K, V) SELECT Id, K, V FROM dbo.Sa;
            INSERT INTO dbo.Sd (Id, K, V) SELECT Id, K, V FROM dbo.Sa;
            INSERT INTO dbo.Se (Id, K, V) SELECT Id, K, V FROM dbo.Sa;
            """,
            _databaseName);
    }

    public async Task DisposeAsync() => await new DatabaseProvisioner(Options).DropIfExistsAsync(_databaseName);

    [Theory]
    [InlineData(1000, 1)]
    [InlineData(3000, 1)]
    [InlineData(6000, 1)]
    [InlineData(20000, 1)]
    [InlineData(50000, 1)]
    public async Task ThreeTableSearch_StopTestAndTaskBudget_MatchServerStageTrace(int rowCount, int pageCount)
    {
        var connectionString = Options.BuildConnectionString(_databaseName);
        await ScaleTablesAsync(connectionString, rowCount, pageCount, "Sa", "Sb", "Sc");

        var trace = await CaptureSearchTraceAsync(
            connectionString,
            "SELECT a.V FROM dbo.Sa a JOIN dbo.Sb b ON a.Id = b.Id JOIN dbo.Sc c ON b.Id = c.Id");

        var stage0 = Assert.Single(trace.Stages, s => s.Stage == 0);
        var control = new StageSearchControl();
        control.CompleteStage(stage0.Cost);
        var budget = StageSearchControl.TaskBudgetForCost(stage0.Cost);

        var serverRanStage1 = trace.Stages.Any(s => s.Stage == 1);
        Assert.Equal(!control.StopSearch(EngineStages.Search0), serverRanStage1);

        var reason = await GetEarlyAbortReasonAsync(
            connectionString,
            "SELECT a.V FROM dbo.Sa a JOIN dbo.Sb b ON a.Id = b.Id JOIN dbo.Sc c ON b.Id = c.Id");
        var stage1Control = new StageSearchControl();
        stage1Control.CompleteStage(trace.Stages.Where(s => s.Stage == 1).Select(s => (double?)s.Cost).FirstOrDefault());
        var expectedReason = !serverRanStage1 ? "GoodEnoughPlanFound"
            : trace.TimeOutAbortTask is not null ? "TimeOut"
            : stage1Control.StopSearch(EngineStages.Search1) ? "GoodEnoughPlanFound"
            : null;
        Assert.Equal(expectedReason, reason);

        if (!serverRanStage1)
        {
            return;
        }

        if (trace.TimeOutAbortTask is { } abortTask)
        {
            Assert.Equal((uint)abortTask, budget);
            Assert.Equal(abortTask, trace.Stages.Single(s => s.Stage == 1).Tasks);
        }
        else
        {
            Assert.True(trace.Stages.Single(s => s.Stage == 1).Tasks < budget);
        }
    }

    [Theory]
    [InlineData(137000, true)]
    [InlineData(138000, false)]
    public async Task TwoTableSearch_StageOneStopUsesCostTimesSlack(int rowCount, bool stopsAfterStageOne)
    {
        var connectionString = Options.BuildConnectionString(_databaseName);
        await ScaleTablesAsync(connectionString, rowCount, 1, "Sa", "Sb");

        var trace = await CaptureSearchTraceAsync(connectionString, "SELECT a.V FROM dbo.Sa a JOIN dbo.Sb b ON a.K = b.K WHERE a.Id = b.Id");

        var stage1 = Assert.Single(trace.Stages, s => s.Stage == 1);
        var control = new StageSearchControl();
        control.CompleteStage(stage1.Cost);
        Assert.Equal(stopsAfterStageOne, control.StopSearch(EngineStages.Search1));

        var reason = await GetEarlyAbortReasonAsync(connectionString, "SELECT a.V FROM dbo.Sa a JOIN dbo.Sb b ON a.K = b.K WHERE a.Id = b.Id");
        Assert.Equal(stopsAfterStageOne ? "GoodEnoughPlanFound" : null, reason);
    }

    [Theory]
    [InlineData(4, false)]
    [InlineData(5, true)]
    public async Task Stage2_RunsOnlyAboveFourTables(int tableCount, bool serverRunsStage2)
    {
        var connectionString = Options.BuildConnectionString(_databaseName);
        string[] names = ["Sa", "Sb", "Sc", "Sd", "Se"];
        await ScaleTablesAsync(connectionString, 50000, 500, names);

        var sql = tableCount == 4
            ? "SELECT a.V FROM dbo.Sa a JOIN dbo.Sb b ON a.Id = b.Id JOIN dbo.Sc c ON b.Id = c.Id JOIN dbo.Sd d ON c.K = d.K"
            : "SELECT a.V FROM dbo.Sa a JOIN dbo.Sb b ON a.Id = b.Id JOIN dbo.Sc c ON b.Id = c.Id JOIN dbo.Sd d ON c.K = d.K JOIN dbo.Se e ON d.Id = e.Id";

        var trace = await CaptureSearchTraceAsync(connectionString, sql);
        Assert.Equal(serverRunsStage2, trace.Stages.Any(s => s.Stage == 2));
        Assert.Equal(serverRunsStage2, StageSearchControl.IsSearch2Applicable(tableCount, new HashSet<int>()));

        var catalog = await new LiveCatalogReader(connectionString).ReadAsync();
        var result = CascadesEngine.Optimize(
            ParseSelect(sql + " OPTION (MAXDOP 1);"),
            catalog,
            CardinalityModelOptions.New(170),
            CostModelContext.From(catalog, statementMaxDop: 1));
        Assert.NotNull(result.Plan);
        if (!serverRunsStage2)
        {
            Assert.NotEqual(OptimizationStage.Search2, result.CompletedStage);
        }
    }

    [Fact]
    public async Task TraceFlag8677And8670_ControlStage2Applicability_LikeServer()
    {
        var connectionString = Options.BuildConnectionString(_databaseName);
        await ScaleTablesAsync(connectionString, 50000, 500, "Sa", "Sb", "Sc", "Sd");
        const string fourTables =
            "SELECT a.V FROM dbo.Sa a JOIN dbo.Sb b ON a.Id = b.Id JOIN dbo.Sc c ON b.Id = c.Id JOIN dbo.Sd d ON c.K = d.K";

        var forced = await CaptureSearchTraceAsync(connectionString, fourTables, "QUERYTRACEON 8677");
        Assert.Contains(forced.Stages, s => s.Stage == 2);
        Assert.DoesNotContain(forced.Stages, s => s.Stage == 1);
        Assert.True(StageSearchControl.IsSearch2Applicable(4, new HashSet<int> { 8677 }));

        string[] fiveTables = ["Sa", "Sb", "Sc", "Sd", "Se"];
        await ScaleTablesAsync(connectionString, 50000, 500, fiveTables);
        const string fiveTableSql =
            "SELECT a.V FROM dbo.Sa a JOIN dbo.Sb b ON a.Id = b.Id JOIN dbo.Sc c ON b.Id = c.Id JOIN dbo.Sd d ON c.K = d.K JOIN dbo.Se e ON d.Id = e.Id";
        var disabled = await CaptureSearchTraceAsync(connectionString, fiveTableSql, "QUERYTRACEON 8670");
        Assert.DoesNotContain(disabled.Stages, s => s.Stage == 2);
        Assert.False(StageSearchControl.IsSearch2Applicable(5, new HashSet<int> { 8670 }));
    }

    [Fact]
    public async Task TraceFlags_ChangeStageApplicabilitySlackAndBudget_LikeServer()
    {
        var connectionString = Options.BuildConnectionString(_databaseName);
        await ScaleTablesAsync(connectionString, 4000, 1, "Sa", "Sb", "Sc");
        const string threeTables = "SELECT a.V FROM dbo.Sa a JOIN dbo.Sb b ON a.Id = b.Id JOIN dbo.Sc c ON b.Id = c.Id";

        var baseline = await CaptureSearchTraceAsync(connectionString, threeTables);
        var stage0 = Assert.Single(baseline.Stages, s => s.Stage == 0);
        var baselineBudget = StageSearchControl.TaskBudgetForCost(stage0.Cost);
        Assert.NotNull(baseline.TimeOutAbortTask);
        Assert.Equal((uint)baseline.TimeOutAbortTask!.Value, baselineBudget);

        foreach (var flag in new[] { 8780, 8788 })
        {
            var extended = await CaptureSearchTraceAsync(connectionString, threeTables, $"QUERYTRACEON {flag}");
            Assert.Null(extended.TimeOutAbortTask);
            Assert.Contains(extended.Stages, s => s.Stage == 1);
            Assert.True(extended.Stages.Single(s => s.Stage == 1).Tasks > baselineBudget);
            Assert.Equal(StageSearchControl.ExtendedTaskBudget, StageSearchControl.TaskBudgetForCost(stage0.Cost, new HashSet<int> { flag }));
        }

        foreach (var (flag, slack) in new[] { (2320, 1.05), (2321, 1.01) })
        {
            var flagged = await CaptureSearchTraceAsync(connectionString, threeTables, $"QUERYTRACEON {flag}");
            Assert.DoesNotContain(flagged.Stages, s => s.Stage == 1);
            Assert.Equal(slack, StageSearchControl.SlackFactorFor(new HashSet<int> { flag }));
            var control = new StageSearchControl(new HashSet<int> { flag });
            control.CompleteStage(stage0.Cost);
            Assert.True(control.StopSearch(EngineStages.Search0));
        }

        var defaultControl = new StageSearchControl();
        defaultControl.CompleteStage(stage0.Cost);
        Assert.False(defaultControl.StopSearch(EngineStages.Search0));

        var noStage0 = await CaptureSearchTraceAsync(connectionString, threeTables, "QUERYTRACEON 8750");
        Assert.DoesNotContain(noStage0.Stages, s => s.Stage == 0);
        Assert.Contains(noStage0.Stages, s => s.Stage == 1);
        Assert.False(StageSearchControl.IsSearch0Applicable(3, new HashSet<int> { 8750 }));
        Assert.True(StageSearchControl.IsSearch0Applicable(3, new HashSet<int>()));
    }

    private static async Task ScaleTablesAsync(string connectionString, int rowCount, int pageCount, params string[] tables)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        foreach (var table in tables)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = $"UPDATE STATISTICS dbo.{table} WITH ROWCOUNT = {rowCount}, PAGECOUNT = {pageCount};";
            await command.ExecuteNonQueryAsync();
        }
    }

    private static async Task<string?> GetEarlyAbortReasonAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await using (var on = connection.CreateCommand())
        {
            on.CommandText = "SET SHOWPLAN_XML ON;";
            await on.ExecuteNonQueryAsync();
        }

        await using var command = connection.CreateCommand();
        command.CommandText = $"{sql} OPTION (MAXDOP 1, RECOMPILE);";
        var xml = (string)(await command.ExecuteScalarAsync())!;
        XNamespace ns = "http://schemas.microsoft.com/sqlserver/2004/07/showplan";
        return XDocument.Parse(xml).Descendants(ns + "StmtSimple").First().Attribute("StatementOptmEarlyAbortReason")?.Value;
    }

    private static async Task<SearchTrace> CaptureSearchTraceAsync(string connectionString, string sql, string? extraHint = null)
    {
        var lines = new List<string>();
        await using var connection = new SqlConnection(connectionString);
        connection.InfoMessage += (_, e) => lines.AddRange(e.Message.Split('\n'));
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        var hints = "QUERYTRACEON 3604, QUERYTRACEON 8675, MAXDOP 1, RECOMPILE" + (extraHint is null ? string.Empty : ", " + extraHint);
        command.CommandText = $"{sql} OPTION ({hints});";
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
            }
        }

        var stages = new List<StageLine>();
        int? abort = null;
        foreach (var line in lines)
        {
            var end = EndSearchPattern().Match(line);
            if (end.Success)
            {
                stages.Add(new StageLine(
                    int.Parse(end.Groups[1].Value, CultureInfo.InvariantCulture),
                    double.Parse(end.Groups[2].Value, CultureInfo.InvariantCulture),
                    int.Parse(end.Groups[3].Value, CultureInfo.InvariantCulture)));
                continue;
            }

            var timeOut = TimeOutPattern().Match(line);
            if (timeOut.Success)
            {
                abort = int.Parse(timeOut.Groups[1].Value, CultureInfo.InvariantCulture);
            }
        }

        return new SearchTrace(stages, abort);
    }

    [GeneratedRegex(@"end search\((\d)\),\s+cost:\s+([0-9.eE+-]+)\s+tasks:\s+(\d+)")]
    private static partial Regex EndSearchPattern();

    [GeneratedRegex(@"Optimizer time out abort at task (\d+)")]
    private static partial Regex TimeOutPattern();

    private static SelectStatement ParseSelect(string sql)
    {
        var parsed = SqlScriptParser.ParseText("oracle.sql", sql);
        Assert.False(parsed.HasErrors);
        return Assert.IsType<SelectStatement>(((TSqlScript)parsed.Fragment!).Batches[0].Statements[0]);
    }
}
