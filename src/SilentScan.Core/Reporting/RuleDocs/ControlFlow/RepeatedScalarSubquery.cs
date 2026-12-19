using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class RepeatedScalarSubquery
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.RepeatedScalarSubquery);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            The engine does not share the two copies; each one scans the table.
            """,
        HowToFixIt: """
            Compute the value once and reference it twice.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Total used twice",
                NoncompliantSql: """
                    SELECT (SELECT SUM(Amount) FROM dbo.Sales) AS Total, (SELECT SUM(Amount) FROM dbo.Sales) / 12 AS Monthly;
                    """,
                NoncompliantExplanation: "dbo.Sales is read twice.",
                CompliantSql: """
                    SELECT s.Total, s.Total / 12 AS Monthly FROM (SELECT SUM(Amount) AS Total FROM dbo.Sales) AS s;
                    """,
                CompliantExplanation: "One read."),
        ]);
}
