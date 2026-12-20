using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ForcedSerial;

internal static class TooManyColumnsForExchange
{
    public static string RuleId => SarifRuleCatalog.ForcedSerialRuleId(ForcedSerialFindingKind.TooManyColumnsForExchange);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            An exchange between parallel threads carries a limited number of columns. A sorted query above the
            limit can only run serial.
            """,
        HowToFixIt: """
            Select only the columns the caller needs.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Very wide sorted join",
                NoncompliantSql: """
                    SELECT * FROM dbo.Wide1 AS a JOIN dbo.Wide2 AS b ON a.Id = b.Id JOIN dbo.Wide3 AS c ON a.Id = c.Id ORDER BY a.Name;
                    """,
                NoncompliantExplanation: "Three thousand columns cannot cross an exchange.",
                CompliantSql: """
                    SELECT a.Id, a.Name, b.Total FROM dbo.Wide1 AS a JOIN dbo.Wide2 AS b ON a.Id = b.Id ORDER BY a.Name;
                    """,
                CompliantExplanation: "Only the needed columns move."),
        ]);
}
