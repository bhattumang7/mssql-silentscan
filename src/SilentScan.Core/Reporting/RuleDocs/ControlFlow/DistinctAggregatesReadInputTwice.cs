using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class DistinctAggregatesReadInputTwice
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.DistinctAggregatesReadInputTwice);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            Each distinct column set is aggregated from its own read of the table.
            """,
        HowToFixIt: """
            Raise the compatibility level, or aggregate from a columnstore.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Two distinct counts",
                NoncompliantSql: """
                    SELECT COUNT(DISTINCT CustomerId), COUNT(DISTINCT ProductId) FROM dbo.Sales;
                    """,
                NoncompliantExplanation: "Below compatibility 150 the table is read twice.",
                CompliantSql: """
                    SELECT COUNT(DISTINCT CustomerId), SUM(DISTINCT CustomerId) FROM dbo.Sales;
                    """,
                CompliantExplanation: "One read serves both."),
        ]);
}
