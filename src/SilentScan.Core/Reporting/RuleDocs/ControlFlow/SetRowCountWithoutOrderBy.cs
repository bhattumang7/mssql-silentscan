using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class SetRowCountWithoutOrderBy
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.SetRowCountWithoutOrderBy);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            `SET ROWCOUNT n` limits every later statement. A SELECT without ORDER BY then returns whichever n rows the plan
            happens to produce first.
            """,
        HowToFixIt: """
            Put TOP with ORDER BY on the query that needs the limit.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Example",
                NoncompliantSql: """
                    SET ROWCOUNT 10;
                    SELECT OrderId FROM dbo.Orders;
                    """,
                NoncompliantExplanation: "Which ten rows come back is not defined.",
                CompliantSql: """
                    SELECT TOP (10) OrderId FROM dbo.Orders ORDER BY OrderId;
                    """,
                CompliantExplanation: "The rows are defined by the ORDER BY."),
        ]);
}
