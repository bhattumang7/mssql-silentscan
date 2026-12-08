using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class IntegerQuotientRounded
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.IntegerQuotientRounded);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            Dividing two integers gives an integer, cut toward zero, so `CEILING` or `ROUND` applied to the
            quotient receives a whole number and returns it unchanged. `CEILING(21 / 10)` is `2`, not `3`: a
            page or batch count computed this way is one short whenever there is a remainder.

            The rule reports `CEILING`, and `ROUND` with a length of zero or more, over a division of two
            integer-typed operands reached through arithmetic and parentheses. `FLOOR`, a `ROUND` with a
            negative length or a truncation argument, a decimal or float operand and the
            `(n + size - 1) / size` form are not reported.
            """,
        HowToFixIt: """
            Make one operand non-integer before the division: `CEILING(RowTotal * 1.0 / PageSize)`.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Page count that drops the last page",
                NoncompliantSql: """
                    CREATE TABLE dbo.Listing (RowTotal INT NOT NULL, PageSize INT NOT NULL);
                    SELECT CEILING(RowTotal / PageSize) AS Pages FROM dbo.Listing;
                    """,
                NoncompliantExplanation: "21 rows in pages of 10 gives 2 pages instead of 3.",
                CompliantSql: """
                    SELECT CEILING(RowTotal * 1.0 / PageSize) AS Pages FROM dbo.Listing;
                    """,
                CompliantExplanation: "The dividend is decimal, so the quotient keeps its fraction and CEILING rounds it up."),
        ]);
}
