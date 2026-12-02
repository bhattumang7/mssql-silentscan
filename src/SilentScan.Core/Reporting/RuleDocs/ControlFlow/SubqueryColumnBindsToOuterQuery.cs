using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class SubqueryColumnBindsToOuterQuery
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.SubqueryColumnBindsToOuterQuery);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            An unqualified column name in a subquery is looked up in the subquery's own FROM sources
            first and, when none of them has that column, in the enclosing query. A typo or a renamed
            column therefore does not raise error 207: `WHERE Id IN (SELECT Id FROM dbo.Archive)` with
            no `Id` column in `dbo.Archive` quietly compares every outer row's `Id` with itself. The
            `IN` is then true for every outer row with a non-NULL `Id`, a `NOT IN` returns nothing, and
            a DELETE or UPDATE built on it touches every row.

            The rule reports it only when every FROM source of the subquery has a known column list
            and none of them has the column, so a correlated reference that is legal and intended is
            not flagged.
            """,
        HowToFixIt: """
            Qualify the column with the subquery's own table or alias (`SELECT a.Id FROM dbo.Archive
            AS a`), which turns a missing column into error 207, or select the column the subquery
            really has.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Subquery selects a column its table does not have",
                NoncompliantSql: """
                    CREATE TABLE dbo.Orders (OrderId INT NOT NULL);
                    CREATE TABLE dbo.OrderArchive (ArchivedOrderId INT NOT NULL);
                    DELETE FROM dbo.Orders
                    WHERE OrderId IN (SELECT OrderId FROM dbo.OrderArchive);
                    """,
                NoncompliantExplanation: "dbo.OrderArchive has no OrderId column (it is named ArchivedOrderId), so OrderId binds to dbo.Orders and the DELETE removes every order.",
                CompliantSql: """
                    DELETE FROM dbo.Orders
                    WHERE OrderId IN (SELECT a.ArchivedOrderId FROM dbo.OrderArchive AS a);
                    """,
                CompliantExplanation: "The column is qualified with the subquery's own table, so a wrong name fails with error 207 instead of binding to the outer query."),
        ]);
}
