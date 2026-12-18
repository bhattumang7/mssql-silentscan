using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class Batch3SessionAndSystemProcDocs
{
    public static RuleDocContent SetTextSizeSilentCap { get; } = new(
        WhyItMatters: """
            SET TEXTSIZE 0 or any value below -1 does not raise an error and does not mean unlimited: the parser silently
            rewrites it to 4096 bytes, silently truncating LOB columns returned to the client.
            """,
        HowToFixIt: "Use SET TEXTSIZE -1 (or SET TEXTSIZE 2147483647) when unlimited LOB output is intended.",
        Examples:
        [
            new RuleDocExample(
                Title: "SET TEXTSIZE 0 resets to 4096",
                NoncompliantSql: "SET TEXTSIZE 0;\nSELECT LargeBody FROM dbo.Articles;",
                NoncompliantExplanation: "TEXTSIZE is silently reset to 4096 bytes, truncating values longer than 4096 bytes.",
                CompliantSql: "SET TEXTSIZE -1;\nSELECT LargeBody FROM dbo.Articles;",
                CompliantExplanation: "SET TEXTSIZE -1 removes the 4096-byte cap."),
        ]);

    public static RuleDocContent SetFmtOnlyOrParseOnlySkipsExecution { get; } = new(
        WhyItMatters: """
            SET FMTONLY ON and SET PARSEONLY ON suppress execution of subsequent statements in the module without raising
            an error. Data modifications and control-flow logic after them are silently skipped until turned off.
            """,
        HowToFixIt: "Remove SET FMTONLY ON / SET PARSEONLY ON, or use sys.dm_exec_describe_first_result_set for metadata.",
        Examples:
        [
            new RuleDocExample(
                Title: "Statements skipped after SET FMTONLY ON",
                NoncompliantSql: "CREATE PROCEDURE dbo.P AS\nBEGIN\n    SET FMTONLY ON;\n    DELETE FROM dbo.Orders WHERE Closed = 1;\nEND;",
                NoncompliantExplanation: "The DELETE statement never runs while FMTONLY is ON.",
                CompliantSql: "CREATE PROCEDURE dbo.P AS\nBEGIN\n    DELETE FROM dbo.Orders WHERE Closed = 1;\nEND;",
                CompliantExplanation: "Without FMTONLY ON the DELETE runs normally."),
        ]);

    public static RuleDocContent SetArithIgnoreSuppressesWarnings { get; } = new(
        WhyItMatters: """
            SET ARITHIGNORE ON suppresses arithmetic overflow and divide-by-zero warning messages when ARITHABORT and
            ANSI_WARNINGS are OFF, allowing NULL results from failed arithmetic to pass silently.
            """,
        HowToFixIt: "Remove SET ARITHIGNORE ON and enable ARITHABORT and ANSI_WARNINGS.",
        Examples:
        [
            new RuleDocExample(
                Title: "ARITHIGNORE suppresses arithmetic warnings",
                NoncompliantSql: "SET ARITHIGNORE ON;\nSELECT 1 / 0;",
                NoncompliantExplanation: "When ARITHABORT and ANSI_WARNINGS are OFF, no warning is emitted for divide-by-zero or overflow.",
                CompliantSql: "SET ANSI_WARNINGS ON;\nSET ARITHABORT ON;\nSELECT NULLIF(0, 0);",
                CompliantExplanation: "Handle zero divisors explicitly with NULLIF and keep ANSI_WARNINGS ON."),
        ]);

    public static RuleDocContent SetForcePlanFreezesJoinOrder { get; } = new(
        WhyItMatters: """
            SET FORCEPLAN ON forces the query optimizer to join tables in the exact order they appear in the FROM clause,
            disabling join reordering and often causing severe plan regressions as data grows.
            """,
        HowToFixIt: "Remove SET FORCEPLAN ON and let the optimizer choose the join order, or fix missing indexes/statistics.",
        Examples:
        [
            new RuleDocExample(
                Title: "FORCEPLAN locks join order",
                NoncompliantSql: "SET FORCEPLAN ON;\nSELECT * FROM dbo.Big b JOIN dbo.Small s ON s.Id = b.SmallId;",
                NoncompliantExplanation: "The optimizer cannot reorder dbo.Small ahead of dbo.Big.",
                CompliantSql: "SELECT * FROM dbo.Big b JOIN dbo.Small s ON s.Id = b.SmallId;",
                CompliantExplanation: "Removing FORCEPLAN ON restores cost-based join reordering."),
        ]);

    public static RuleDocContent NestedBeginTranWithMarkIgnored { get; } = new(
        WhyItMatters: """
            WITH MARK only applies to the outermost BEGIN TRANSACTION. A nested BEGIN TRANSACTION ... WITH MARK emits a
            severity-10 warning and silently ignores the mark, so no log mark is recorded.
            """,
        HowToFixIt: "Place WITH MARK only on the outermost BEGIN TRANSACTION, or omit it on nested transactions.",
        Examples:
        [
            new RuleDocExample(
                Title: "Nested WITH MARK is ignored",
                NoncompliantSql: "BEGIN TRAN OuterTx WITH MARK N'outer';\nBEGIN TRAN InnerTx WITH MARK N'inner';\nCOMMIT;\nCOMMIT;",
                NoncompliantExplanation: "The inner WITH MARK N'inner' is silently ignored.",
                CompliantSql: "BEGIN TRAN OuterTx WITH MARK N'outer';\nBEGIN TRAN InnerTx;\nCOMMIT;\nCOMMIT;",
                CompliantExplanation: "Only the outer transaction specifies WITH MARK."),
        ]);

    public static RuleDocContent SpGetAppLockPitfall { get; } = new(
        WhyItMatters: """
            sys.sp_getapplock signals invalid @LockMode or @LockOwner via a severity-10 message and returns -999 without
            entering TRY...CATCH, and runtime failures (-1, -2, -3) also return via status code only. Calling it without
            checking the return code silently proceeds without holding the lock.
            """,
        HowToFixIt: "Capture the return code (EXEC @rc = sys.sp_getapplock ...) and treat values < 0 as failure (1 means granted after waiting).",
        Examples:
        [
            new RuleDocExample(
                Title: "Unchecked sp_getapplock return status",
                NoncompliantSql: "EXEC sys.sp_getapplock @Resource = N'Job', @LockMode = N'Exclusive';",
                NoncompliantExplanation: "If the lock times out, fails, or has an invalid owner/mode, execution continues without the lock.",
                CompliantSql: "DECLARE @rc INT;\nEXEC @rc = sys.sp_getapplock @Resource = N'Job', @LockMode = N'Exclusive', @LockOwner = N'Session';\nIF @rc < 0 THROW 50000, 'Failed to acquire applock.', 1;",
                CompliantExplanation: "Capturing @rc and checking @rc < 0 catches all lock failures and waited-success (1)."),
        ]);

    public static RuleDocContent SpSendDbMailPitfall { get; } = new(
        WhyItMatters: """
            msdb.dbo.sp_send_dbmail silently suppresses query errors when @exclude_query_output = 1 and @append_query_error = 0,
            truncates @subject at 255 characters, and defaults @query_no_truncate = 0 which truncates large result columns at 256 characters.
            """,
        HowToFixIt: "Capture the return code, pass @query_no_truncate = 1 when full column output is needed, and keep @subject within 255 characters.",
        Examples:
        [
            new RuleDocExample(
                Title: "Suppressed query error in sp_send_dbmail",
                NoncompliantSql: "EXEC msdb.dbo.sp_send_dbmail @recipients = N'a@b.com', @query = N'SELECT 1/0', @exclude_query_output = 1;",
                NoncompliantExplanation: "The query fails silently without raising an error or sending mail.",
                CompliantSql: "DECLARE @rc INT;\nEXEC @rc = msdb.dbo.sp_send_dbmail @recipients = N'a@b.com', @query = N'SELECT 1', @exclude_query_output = 1, @append_query_error = 1;\nIF @rc <> 0 THROW 50000, 'sp_send_dbmail failed.', 1;",
                CompliantExplanation: "Capturing @rc and setting @append_query_error = 1 surfaces failures."),
        ]);

    public static RuleDocContent SystemProcAntiPattern { get; } = new(
        WhyItMatters: """
            Legacy system procedures carry silent side effects: sp_updatestats defaults to @resample = 'NO' (downgrading FULLSCAN
            statistics), sp_helptext splits lines at 255 characters, sp_depends reads stale sysdepends, sp_rename leaves
            sys.sql_modules definitions stale, and sp_addtype ignores @owner <> 'dbo'.
            """,
        HowToFixIt: "Pass @resample = 'RESAMPLE' to sp_updatestats, use OBJECT_DEFINITION() instead of sp_helptext, sys.dm_sql_referencing_entities instead of sp_depends, and CREATE TYPE instead of sp_addtype.",
        Examples:
        [
            new RuleDocExample(
                Title: "sp_updatestats without RESAMPLE",
                NoncompliantSql: "EXEC sys.sp_updatestats;",
                NoncompliantExplanation: "Downgrades FULLSCAN statistics to default sampling and skips columnstore indexes.",
                CompliantSql: "EXEC sys.sp_updatestats @resample = 'RESAMPLE';",
                CompliantExplanation: "Preserves existing sampling rates via RESAMPLE."),
        ]);
}
