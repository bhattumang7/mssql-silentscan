using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class FormatPrecisionTakenAsCustom
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.FormatPrecisionTakenAsCustom);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            `FORMAT` accepts a precision of at most 99 after a standard letter.
            """,
        HowToFixIt: """
            Lower the precision.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Precision too large",
                NoncompliantSql: """
                    SELECT FORMAT(1234.5, 'N100');
                    """,
                NoncompliantExplanation: "Prints the pattern, not the number.",
                CompliantSql: """
                    SELECT FORMAT(1234.5, 'N99');
                    """,
                CompliantExplanation: "Prints the number."),
        ]);
}
