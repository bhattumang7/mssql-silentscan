using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class CursorLoopReadsAnotherFetchStatus
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.CursorLoopReadsAnotherFetchStatus);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            `@@FETCH_STATUS` describes the last FETCH of any cursor. A cursor loop that fetches its own row and then runs
            another cursor tests the other cursor when it loops.
            """,
        HowToFixIt: """
            Fetch the outer cursor last, or keep its status in a variable.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Example",
                NoncompliantSql: """
                    DECLARE @order INT, @line INT;
                    DECLARE orders CURSOR LOCAL STATIC FOR SELECT 1;
                    DECLARE lines CURSOR LOCAL STATIC FOR SELECT 1;
                    OPEN orders;
                    OPEN lines;
                    FETCH NEXT FROM orders INTO @order;
                    WHILE @@FETCH_STATUS = 0
                    BEGIN
                        FETCH NEXT FROM orders INTO @order;
                        FETCH NEXT FROM lines INTO @line;
                    END
                    """,
                NoncompliantExplanation: "The condition tests the status of the lines cursor.",
                CompliantSql: """
                    DECLARE @order INT, @line INT;
                    DECLARE orders CURSOR LOCAL STATIC FOR SELECT 1;
                    DECLARE lines CURSOR LOCAL STATIC FOR SELECT 1;
                    OPEN orders;
                    OPEN lines;
                    FETCH NEXT FROM orders INTO @order;
                    WHILE @@FETCH_STATUS = 0
                    BEGIN
                        FETCH NEXT FROM lines INTO @line;
                        FETCH NEXT FROM orders INTO @order;
                    END
                    """,
                CompliantExplanation: "The condition tests the status of the orders cursor."),
        ]);
}
