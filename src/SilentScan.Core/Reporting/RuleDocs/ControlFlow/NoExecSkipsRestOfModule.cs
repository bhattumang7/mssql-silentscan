using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class NoExecSkipsRestOfModule
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.NoExecSkipsRestOfModule);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            While SET NOEXEC is ON the engine compiles the statements that follow but does not run them. The only
            statement that still runs is the one that turns NOEXEC off. Inside a stored procedure every later statement
            is skipped without an error or a message, including data changes, result sets and variable assignments,
            and the option reverts when the procedure returns, so the caller continues as normal and nothing shows
            that part of the procedure never ran.
            """,
        HowToFixIt: """
            Remove the SET NOEXEC ON from the procedure. A procedure that needs a dry run should branch on a parameter
            instead of switching the session into compile-only mode.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Statements after SET NOEXEC ON",
                NoncompliantSql: """
                    CREATE PROCEDURE dbo.Archive AS
                    BEGIN
                        SET NOEXEC ON;
                        DELETE FROM dbo.Orders WHERE Closed = 1;
                    END
                    """,
                NoncompliantExplanation: "The DELETE is compiled but never runs, and the call returns without an error.",
                CompliantSql: """
                    CREATE PROCEDURE dbo.Archive AS
                    BEGIN
                        DELETE FROM dbo.Orders WHERE Closed = 1;
                    END
                    """,
                CompliantExplanation: "Without the option the DELETE runs."),
        ]);
}
