using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class LikeNeverMatchesNumericText
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.LikeNeverMatchesNumericText);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            `LIKE` converts a number to its short default text first.
            """,
        HowToFixIt: """
            Compare numbers, not text.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Digits the text does not have",
                NoncompliantSql: """
                    SELECT Id FROM dbo.Invoice WHERE Amount LIKE '%5678';
                    """,
                NoncompliantExplanation: "Never matches a money column.",
                CompliantSql: """
                    SELECT Id FROM dbo.Invoice WHERE Amount = 1234.5678;
                    """,
                CompliantExplanation: "Compares the number."),
        ]);
}
