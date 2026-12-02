using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class SubqueryColumnComparedWithItself
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.SubqueryColumnComparedWithItself);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            A bare column name in a subquery is looked up in the subquery's own `FROM` sources first, and
            only when none of them has it in the enclosing query. In `EXISTS (SELECT 1 FROM dbo.Items AS i
            WHERE i.OrderId = OrderId)` the bare `OrderId` belongs to `dbo.Items` as well, so the
            predicate compares `i.OrderId` with itself. It is true for every row that is not NULL, the
            `EXISTS` is true whenever `dbo.Items` has a row, and a `DELETE` or `UPDATE` built on it
            touches every row of the outer table, with no error. With `<>`, `<` or `>` the predicate is
            never true.

            The rule reports a comparison inside a subquery in which one operand is qualified with a
            `FROM` source of the subquery, the other is the same column name unqualified, and an
            enclosing query also has a column of that name, so a correlation was plausible. A
            comparison with the enclosing query's column qualified, or with two unqualified names, is
            not reported.
            """,
        HowToFixIt: """
            Qualify the enclosing query's column with its table or alias (`i.OrderId = o.OrderId`).
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Correlation that compares a column with itself",
                NoncompliantSql: """
                    CREATE TABLE dbo.Orders (OrderId INT NOT NULL, Total INT NOT NULL);
                    CREATE TABLE dbo.Items (OrderId INT NOT NULL, Qty INT NOT NULL);
                    SELECT o.Total
                    FROM dbo.Orders AS o
                    WHERE EXISTS (SELECT 1 FROM dbo.Items AS i WHERE i.OrderId = OrderId);
                    """,
                NoncompliantExplanation: "OrderId binds to dbo.Items, so the EXISTS is true for every order as soon as dbo.Items has a row.",
                CompliantSql: """
                    SELECT o.Total
                    FROM dbo.Orders AS o
                    WHERE EXISTS (SELECT 1 FROM dbo.Items AS i WHERE i.OrderId = o.OrderId);
                    """,
                CompliantExplanation: "The enclosing query's column is qualified, so each order is matched with its own items."),
        ]);
}
