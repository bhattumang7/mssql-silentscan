using SilentScan.Core.Catalog;
using SilentScan.Core.Parsing;
using SilentScan.Core.Predicates;

namespace SilentScan.Tests.Predicates;

public sealed class Batch3SessionAndSystemProcScannerTests
{
    private static IReadOnlyList<ControlFlowRiskFinding> Scan(string sql)
    {
        var result = SqlScriptParser.ParseText("test.sql", sql);
        Assert.False(result.HasErrors, string.Join("; ", result.Errors.Select(e => e.Message)));
        return ControlFlowRiskScanner.Scan(result, new DatabaseCatalog());
    }

    [Theory]
    [InlineData("SET TEXTSIZE 0;", true)]
    [InlineData("SET TEXTSIZE -5;", true)]
    [InlineData("SET TEXTSIZE -1;", false)]
    [InlineData("SET TEXTSIZE 8192;", false)]
    public void SetTextSize_ZeroOrBelowMinusOne_FiresSilentCap(string sql, bool fires) =>
        Assert.Equal(fires, Scan(sql).Any(f => f.Kind == ControlFlowRiskFindingKind.SetTextSizeSilentCap));

    [Theory]
    [InlineData("CREATE PROCEDURE dbo.P AS BEGIN SET FMTONLY ON; SELECT 1; END;", true)]
    [InlineData("CREATE PROCEDURE dbo.P AS BEGIN SET PARSEONLY ON; SELECT 1; END;", true)]
    [InlineData("CREATE PROCEDURE dbo.P AS BEGIN SET FMTONLY ON; SET FMTONLY OFF; SELECT 1; END;", false)]
    [InlineData("CREATE PROCEDURE dbo.P AS BEGIN SET FMTONLY ON; END;", false)]
    public void SetFmtOnlyOrParseOnly_WithSubsequentStatements_Fires(string sql, bool fires) =>
        Assert.Equal(fires, Scan(sql).Any(f => f.Kind == ControlFlowRiskFindingKind.SetFmtOnlyOrParseOnlySkipsExecution));

    [Theory]
    [InlineData("SET ARITHIGNORE ON; SELECT 1/0;", true)]
    [InlineData("SET ARITHIGNORE OFF; SELECT 1/0;", false)]
    public void SetArithIgnoreOn_Fires(string sql, bool fires) =>
        Assert.Equal(fires, Scan(sql).Any(f => f.Kind == ControlFlowRiskFindingKind.SetArithIgnoreSuppressesWarnings));

    [Theory]
    [InlineData("SET FORCEPLAN ON; SELECT 1;", true)]
    [InlineData("SET FORCEPLAN OFF; SELECT 1;", false)]
    public void SetForcePlanOn_Fires(string sql, bool fires) =>
        Assert.Equal(fires, Scan(sql).Any(f => f.Kind == ControlFlowRiskFindingKind.SetForcePlanFreezesJoinOrder));

    [Theory]
    [InlineData("BEGIN TRAN T1 WITH MARK N'm1'; BEGIN TRAN T2 WITH MARK N'm2'; COMMIT; COMMIT;", true)]
    [InlineData("BEGIN TRAN T1 WITH MARK N'm1'; BEGIN TRAN T2; COMMIT; COMMIT;", false)]
    [InlineData("BEGIN TRAN T1 WITH MARK N'm1'; COMMIT; BEGIN TRAN T2 WITH MARK N'm2'; COMMIT;", false)]
    public void NestedBeginTranWithMark_FiresOnlyWhenOuterMarkIsActive(string sql, bool fires) =>
        Assert.Equal(fires, Scan(sql).Any(f => f.Kind == ControlFlowRiskFindingKind.NestedBeginTranWithMarkIgnored));

    [Theory]
    [InlineData("EXEC sys.sp_getapplock @Resource = N'R', @LockMode = N'Exclusive';", true)]
    [InlineData("DECLARE @rc INT; EXEC @rc = sys.sp_getapplock @Resource = N'R', @LockMode = N'Bogus';", true)]
    [InlineData("DECLARE @rc INT; EXEC @rc = sys.sp_getapplock @Resource = N'R', @LockMode = N'Exclusive', @LockOwner = N'BadOwner';", true)]
    [InlineData("DECLARE @rc INT; EXEC @rc = sys.sp_getapplock @Resource = N'R', @LockMode = N'Exclusive', @LockOwner = N'Session';", false)]
    public void SpGetAppLock_UncheckedOrInvalidModeOwner_Fires(string sql, bool fires) =>
        Assert.Equal(fires, Scan(sql).Any(f => f.Kind == ControlFlowRiskFindingKind.SpGetAppLockPitfall));

    [Theory]
    [InlineData("EXEC msdb.dbo.sp_send_dbmail @recipients = N'a@b.com', @query = N'SELECT 1', @exclude_query_output = 1;", true)]
    [InlineData("EXEC msdb.dbo.sp_send_dbmail @recipients = N'a@b.com', @query = N'SELECT 1';", true)]
    [InlineData("DECLARE @rc INT; EXEC @rc = msdb.dbo.sp_send_dbmail @recipients = N'a@b.com', @query = N'SELECT 1', @exclude_query_output = 1, @append_query_error = 1;", false)]
    [InlineData("DECLARE @rc INT; EXEC @rc = msdb.dbo.sp_send_dbmail @recipients = N'a@b.com', @query = N'SELECT 1', @query_no_truncate = 1;", false)]
    public void SpSendDbMail_SuppressedOrTruncated_Fires(string sql, bool fires) =>
        Assert.Equal(fires, Scan(sql).Any(f => f.Kind == ControlFlowRiskFindingKind.SpSendDbMailPitfall));

    [Theory]
    [InlineData("EXEC sys.sp_updatestats;", true)]
    [InlineData("EXEC sys.sp_updatestats @resample = 'RESAMPLE';", false)]
    [InlineData("EXEC sys.sp_helptext N'dbo.P';", true)]
    [InlineData("EXEC sys.sp_depends N'dbo.T';", true)]
    [InlineData("EXEC sys.sp_rename N'dbo.T', N'T2';", true)]
    [InlineData("EXEC sys.sp_addtype N'MyInt', N'INT', N'NULL', N'other';", true)]
    [InlineData("EXEC sys.sp_addtype N'MyInt', N'INT', N'NULL', N'dbo';", false)]
    public void LegacySystemProc_Pitfalls_FireWhenExpected(string sql, bool fires) =>
        Assert.Equal(fires, Scan(sql).Any(f => f.Kind == ControlFlowRiskFindingKind.SystemProcAntiPattern));
}
