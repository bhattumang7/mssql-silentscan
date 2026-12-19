using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class GenerateSeriesEstimatesFiftyRows
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.GenerateSeriesEstimatesFiftyRows);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            A large series estimated at 50 rows leads to small memory grants and loop joins.
            """,
        HowToFixIt: """
            Pass the bound as a parameter, or recompile on compatibility level 170.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Variable bound",
                NoncompliantSql: """
                    DECLARE @n int = 100000;
                    SELECT value FROM GENERATE_SERIES(1, @n);
                    """,
                NoncompliantExplanation: "The estimate is 50 rows.",
                CompliantSql: """
                    SELECT value FROM GENERATE_SERIES(1, 100000);
                    """,
                CompliantExplanation: "The estimate is exact."),
        ]);
}
