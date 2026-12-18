using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.Query;

internal static class ForXmlAutoMissingOrder
{
    public static string RuleId => SarifRuleCatalog.ForXmlAutoMissingOrderRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            FOR XML AUTO nests child elements under a parent element only when consecutive rows
            have equal parent-table values. Without an ORDER BY clause, SQL Server chooses any
            access path order, so adding an index or changing the plan silently changes both the
            XML element order and whether parent elements are merged or split.
            """,
        HowToFixIt: """
            Add an explicit ORDER BY clause that orders by parent-table key columns before child
            columns.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "FOR XML AUTO without ORDER BY",
                NoncompliantSql: """
                    SELECT p.Id, c.Name
                    FROM dbo.Parent AS p
                    JOIN dbo.Child AS c ON c.ParentId = p.Id
                    FOR XML AUTO;
                    """,
                NoncompliantExplanation: "Without ORDER BY, rows for the same parent can arrive non-adjacently and split into separate parent elements.",
                CompliantSql: """
                    SELECT p.Id, c.Name
                    FROM dbo.Parent AS p
                    JOIN dbo.Child AS c ON c.ParentId = p.Id
                    ORDER BY p.Id, c.Id
                    FOR XML AUTO;
                    """,
                CompliantExplanation: "Ordering by p.Id keeps all child rows for each parent adjacent so FOR XML AUTO nests them under one parent element."),
        ]);
}
