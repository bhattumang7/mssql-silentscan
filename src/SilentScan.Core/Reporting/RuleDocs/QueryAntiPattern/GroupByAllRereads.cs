using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.QueryAntiPattern;

internal static class GroupByAllRereads
{
    public static string RuleId => SarifRuleCatalog.QueryAntiPatternRuleId(QueryAntiPatternFindingKind.GroupByAllRereads);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            GROUP BY ALL with a WHERE clause has to return the groups the filter removed as well, so the
            engine reads the table twice: once for the filtered rows and once for every group key.
            """,
        HowToFixIt: """
            Drop ALL when the empty groups are not needed. When they are, join the aggregated rows to a
            small table or indexed list of the group keys.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Keeping empty groups",
                NoncompliantSql: """
                    SELECT Region, COUNT(*) AS Orders FROM dbo.Orders WHERE Status = 1 GROUP BY ALL Region;
                    """,
                NoncompliantExplanation: "dbo.Orders is read twice.",
                CompliantSql: """
                    SELECT Region, COUNT(*) AS Orders FROM dbo.Orders WHERE Status = 1 GROUP BY Region;
                    """,
                CompliantExplanation: "The table is read once."),
        ]);
}
