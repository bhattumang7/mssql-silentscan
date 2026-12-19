using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class GenerateSeriesAlwaysEmpty
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.GenerateSeriesAlwaysEmpty);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            `GENERATE_SERIES` returns nothing when the step has the wrong sign.
            """,
        HowToFixIt: """
            Omit the step, or give it the right sign.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Wrong sign",
                NoncompliantSql: """
                    SELECT value FROM GENERATE_SERIES(10, 1, 1);
                    """,
                NoncompliantExplanation: "No rows.",
                CompliantSql: """
                    SELECT value FROM GENERATE_SERIES(10, 1);
                    """,
                CompliantExplanation: "Ten rows, counting down."),
        ]);
}
