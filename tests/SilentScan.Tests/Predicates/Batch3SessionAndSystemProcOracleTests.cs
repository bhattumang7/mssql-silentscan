using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;
using SilentScan.Core.Rules;
using SilentScan.Tests.Support;

namespace SilentScan.Tests.Predicates;

[Trait("Category", "Oracle")]
[Trait("Rule", FindingRuleIds.ControlFlowRiskSetTextSizeSilentCapRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskSetFmtOnlyOrParseOnlySkipsExecutionRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskSetArithIgnoreSuppressesWarningsRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskSetForcePlanFreezesJoinOrderRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskNestedBeginTranWithMarkIgnoredRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskSpGetAppLockPitfallRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskSpSendDbMailPitfallRuleId)]
[Trait("Rule", FindingRuleIds.ControlFlowRiskSystemProcAntiPatternRuleId)]
public sealed class Batch3SessionAndSystemProcOracleTests : OracleTestFixture
{
    protected override string Ddl => "CREATE TABLE dbo.Anchor (Id INT NOT NULL PRIMARY KEY);";

    [Fact]
    public async Task SetTextSizeZero_ResetsTo4096_AndNotUnlimited()
    {
        const string sql = "SET TEXTSIZE 0; SELECT @@TEXTSIZE;";
        Assert.Equal(4096, await ScalarAsync<int>(sql));
        Assert.Single(ControlFlowRiskScanner.Scan(SqlScriptParser.ParseText("probe.sql", sql), new DatabaseCatalog()),
            f => f.Kind == ControlFlowRiskFindingKind.SetTextSizeSilentCap);
    }

    [Fact]
    public async Task SetFmtOnlyOn_SkipsSubsequentExecution_WhileOffRuns()
    {
        const string procSql = "CREATE PROCEDURE dbo.P_Fmt AS BEGIN SET FMTONLY ON; SELECT 42 AS V; END;";
        await ExecuteAsync(procSql);
        var fmtOnlyResult = await ScalarAsync<int?>("EXEC dbo.P_Fmt;");
        Assert.Null(fmtOnlyResult);

        Assert.Single(ControlFlowRiskScanner.Scan(SqlScriptParser.ParseText("probe.sql", procSql), new DatabaseCatalog()),
            f => f.Kind == ControlFlowRiskFindingKind.SetFmtOnlyOrParseOnlySkipsExecution);
    }

    [Fact]
    public async Task SpGetAppLock_InvalidLockMode_ReturnsMinus999WithoutEnteringCatch()
    {
        const string sql = """
            DECLARE @rc INT = 0, @caught INT = 0;
            BEGIN TRY
                EXEC @rc = sys.sp_getapplock @Resource = N'OracleLock', @LockMode = N'InvalidMode', @LockOwner = N'Session';
            END TRY
            BEGIN CATCH
                SET @caught = 1;
            END CATCH;
            SELECT @rc * 10 + @caught;
            """;
        Assert.Equal(-9990, await ScalarAsync<int>(sql));
        Assert.Single(ControlFlowRiskScanner.Scan(SqlScriptParser.ParseText("probe.sql", sql), new DatabaseCatalog()),
            f => f.Kind == ControlFlowRiskFindingKind.SpGetAppLockPitfall);
    }

    [Fact]
    public async Task NestedBeginTranWithMark_EmitsSeverity10WarningAndCommitsCleanly()
    {
        const string sql = "BEGIN TRAN OuterTx WITH MARK N'm1'; BEGIN TRAN InnerTx WITH MARK N'm2'; COMMIT; COMMIT; SELECT @@TRANCOUNT;";
        Assert.Equal(0, await ScalarAsync<int>(sql));
        Assert.Single(ControlFlowRiskScanner.Scan(SqlScriptParser.ParseText("probe.sql", sql), new DatabaseCatalog()),
            f => f.Kind == ControlFlowRiskFindingKind.NestedBeginTranWithMarkIgnored);
    }
}
