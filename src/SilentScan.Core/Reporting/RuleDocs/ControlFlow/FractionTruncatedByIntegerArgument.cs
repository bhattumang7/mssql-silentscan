using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class FractionTruncatedByIntegerArgument
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.FractionTruncatedByIntegerArgument);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            The fraction is dropped before the function runs.
            """,
        HowToFixIt: """
            Use an integer type, or round first.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Fractional function code",
                NoncompliantSql: """
                    DECLARE @f decimal(3,1) = 0.5;
                    SELECT ROUND(2.567, 2, @f);
                    """,
                NoncompliantExplanation: "The value is rounded, not truncated.",
                CompliantSql: """
                    DECLARE @f int = 1;
                    SELECT ROUND(2.567, 2, @f);
                    """,
                CompliantExplanation: "The value is truncated as asked."),
        ]);
}
