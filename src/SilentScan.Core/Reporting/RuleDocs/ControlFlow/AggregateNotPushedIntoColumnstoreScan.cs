using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class AggregateNotPushedIntoColumnstoreScan
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.AggregateNotPushedIntoColumnstoreScan);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            The scan has to pass every row up to an aggregate operator.
            """,
        HowToFixIt: """
            Use an eligible column type.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Sum of a float",
                NoncompliantSql: """
                    SELECT SUM(AmountFloat) FROM dbo.SalesColumnstore;
                    """,
                NoncompliantExplanation: "Every row leaves the scan.",
                CompliantSql: """
                    SELECT SUM(AmountBigint) FROM dbo.SalesColumnstore;
                    """,
                CompliantExplanation: "The scan returns partial sums."),
        ]);
}
