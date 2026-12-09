using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class ColonFractionReadAsMilliseconds
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.ColonFractionReadAsMilliseconds);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            Digits after a third colon in a time literal are milliseconds, not a decimal fraction. 10:11:12:5 is
            five milliseconds past, not half a second.
            """,
        HowToFixIt: """
            Write the fraction after a period, or give all three digits.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Half a second written with a colon",
                NoncompliantSql: """
                    SELECT CAST('10:11:12:5' AS TIME(3));
                    """,
                NoncompliantExplanation: "The result is 10:11:12.005.",
                CompliantSql: """
                    SELECT CAST('10:11:12.5' AS TIME(3));
                    """,
                CompliantExplanation: "The result is 10:11:12.500."),
        ]);
}
