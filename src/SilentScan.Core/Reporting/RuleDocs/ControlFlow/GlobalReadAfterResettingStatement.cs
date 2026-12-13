using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class GlobalReadAfterResettingStatement
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.GlobalReadAfterResettingStatement);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            `@@ROWCOUNT` and `@@ERROR` describe only the statement that ran last. Almost every
            statement replaces them, including statements that return no rows and cannot fail:
            `SET NOCOUNT ON` and every other `SET` option, `PRINT`, `WAITFOR`, `RAISERROR` with a
            severity of 10 or less, `BEGIN`/`COMMIT TRANSACTION`, evaluating an `IF`, and a
            `DECLARE` with an initializer. After any of these `@@ROWCOUNT` is 0 (1 after a `SET @variable = ...` or a
            `DECLARE @variable = ...`) and `@@ERROR` is 0, whatever the INSERT, UPDATE, DELETE or
            MERGE before it did. A `DECLARE` without an initializer leaves both untouched, and a read
            of one of them is itself a statement that resets it, so a second read in a later
            statement sees the value left by the first read's statement. The same applies inside an
            `IF` that follows the DML: the predicate resets both values, so a read in the first
            statement of a branch or in an `ELSE IF` predicate never sees the DML's values.

            Code that checks `IF @@ERROR <> 0` after a `PRINT`, or `IF @@ROWCOUNT = 0` after a
            `SET`, therefore never sees the failure or the row count it was written for, and no
            error is raised.
            """,
        HowToFixIt: """
            Read `@@ROWCOUNT` and `@@ERROR` in the statement right after the DML, or capture both in
            one statement into variables (`SELECT @Rows = @@ROWCOUNT, @Err = @@ERROR;`) and test the
            variables afterwards.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Error check after a PRINT",
                NoncompliantSql: """
                    CREATE PROCEDURE dbo.usp_Archive AS
                    BEGIN
                        UPDATE dbo.Orders SET Archived = 1 WHERE OrderDate < '20200101';
                        PRINT 'archived';
                        IF @@ERROR <> 0 RETURN 1;
                    END;
                    """,
                NoncompliantExplanation: "PRINT resets @@ERROR to 0, so a failed UPDATE is never noticed.",
                CompliantSql: """
                    CREATE PROCEDURE dbo.usp_Archive AS
                    BEGIN
                        DECLARE @Err INT;
                        UPDATE dbo.Orders SET Archived = 1 WHERE OrderDate < '20200101';
                        SET @Err = @@ERROR;
                        PRINT 'archived';
                        IF @Err <> 0 RETURN 1;
                    END;
                    """,
                CompliantExplanation: "@@ERROR is copied into a variable in the statement right after the UPDATE and the variable is tested later."),
        ]);
}
