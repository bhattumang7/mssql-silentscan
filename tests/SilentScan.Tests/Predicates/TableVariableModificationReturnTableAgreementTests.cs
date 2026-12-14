using SilentScan.Core.Predicates;
using SilentScan.Tests.Support;
using SilentScan.Verify;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ForcedSerialTableVariableModificationRuleId)]
public abstract class TableVariableModificationReturnTableAgreementTests : OracleTestFixture
{
    private const string Reason = "TableVariableTransactionsDoNotSupportParallelNestedTransaction";

    private const string Heavy = "SELECT a.Grp, COUNT(*) FROM dbo.Big AS a JOIN dbo.Big AS b ON a.Id = b.Id + 0 GROUP BY a.Grp OPTION (MAXDOP 0, USE HINT ('ENABLE_PARALLEL_PLAN_PREFERENCE'))";

    protected override string Ddl => FullDdl;

    private static string FullDdl =>
        "CREATE TABLE dbo.Big (Id INT NOT NULL, Grp INT NOT NULL);\nGO\n"
        + $"CREATE FUNCTION dbo.F_Return() RETURNS @r TABLE (Grp INT, Cnt INT) AS BEGIN INSERT INTO @r (Grp, Cnt) {Heavy}; RETURN; END\nGO\n"
        + $"CREATE FUNCTION dbo.F_Local() RETURNS INT AS BEGIN DECLARE @l TABLE (Grp INT, Cnt INT); INSERT INTO @l (Grp, Cnt) {Heavy}; RETURN 1; END\nGO\n"
        + "CREATE TYPE dbo.GrpCnt AS TABLE (Grp INT, Cnt INT);\nGO\n"
        + $"CREATE PROCEDURE dbo.P_TableType AS BEGIN DECLARE @v dbo.GrpCnt; INSERT INTO @v (Grp, Cnt) {Heavy}; END\nGO\n"
        + $"CREATE PROCEDURE dbo.P_TableTypeDelete AS BEGIN DECLARE @v dbo.GrpCnt; DELETE x FROM @v AS x JOIN dbo.Big AS a ON a.Grp = x.Grp JOIN dbo.Big AS b ON a.Id = b.Id + 0 OPTION (MAXDOP 0, USE HINT ('ENABLE_PARALLEL_PLAN_PREFERENCE')); END\nGO\n"
        + $"CREATE PROCEDURE dbo.P_TempTable AS BEGIN CREATE TABLE #t (Grp INT, Cnt INT); INSERT INTO #t (Grp, Cnt) {Heavy}; END\nGO\n";

    protected override async Task SeedAsync() =>
        await ExecuteAsync("INSERT INTO dbo.Big (Id, Grp) SELECT TOP (60000) ROW_NUMBER() OVER (ORDER BY (SELECT 1)), ROW_NUMBER() OVER (ORDER BY (SELECT 1)) % 100 FROM sys.all_columns AS a CROSS JOIN sys.all_columns AS b;");

    public static TheoryData<string, string, bool> FunctionCalls() => new()
    {
        { "F_Return", "SELECT COUNT(*) FROM dbo.F_Return();", true },
        { "F_Local", "SELECT dbo.F_Local();", true },
        { "P_TableType", "EXEC dbo.P_TableType;", true },
        { "P_TableTypeDelete", "EXEC dbo.P_TableTypeDelete;", true },
        { "P_TempTable", "EXEC dbo.P_TempTable;", false },
    };

    [Theory]
    [MemberData(nameof(FunctionCalls))]
    public async Task ScannerFlagsTheTableVariableExactlyWhereTheEnginePlansItsModificationSerial(string function, string call, bool serial)
    {
        await ExecuteAsync(call);
        var plan = await ScalarAsync<string>(
            $"SELECT TOP (1) CAST(p.query_plan AS NVARCHAR(MAX)) FROM sys.dm_exec_cached_plans AS c CROSS APPLY sys.dm_exec_query_plan(c.plan_handle) AS p WHERE p.objectid = OBJECT_ID(N'dbo.{function}') AND p.query_plan IS NOT NULL");

        var report = await EngineAuthoritativeScan.ScanOnAsync(FullDdl, Options, null);
        var flagged = report.FindingsByRuleId.Values.SelectMany(findings => findings).OfType<ForcedSerialFinding>()
            .Any(f => f.Kind == ForcedSerialFindingKind.TableVariableModification && f.SourcePath == $"dbo.{function}");

        Assert.NotNull(plan);
        Assert.Equal(serial, plan.Contains($"NonParallelPlanReason=\"{Reason}\"", StringComparison.Ordinal));
        Assert.Equal(!serial, plan.Contains("PhysicalOp=\"Parallelism\"", StringComparison.Ordinal));
        Assert.Equal(serial, flagged);
    }
}

public sealed class TableVariableModificationReturnTableOnDockerTests : TableVariableModificationReturnTableAgreementTests
{
}

public sealed class TableVariableModificationReturnTableOnLatestTests : TableVariableModificationReturnTableAgreementTests
{
    protected override SqlServerOptions Options => SqlServerOptions.LocalDockerLatest;
}
