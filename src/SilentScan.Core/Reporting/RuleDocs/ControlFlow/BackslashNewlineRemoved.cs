using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class BackslashNewlineRemoved
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.BackslashNewlineRemoved);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            The engine treats a backslash before a line break as a line continuation.
            """,
        HowToFixIt: """
            Keep the backslash away from the end of the line.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Backslash at the end of a line",
                NoncompliantSql: """
                    SELECT 'ab\
                    cd';
                    """,
                NoncompliantExplanation: "The value is abcd.",
                CompliantSql: """
                    SELECT 'ab\' + CHAR(10) + 'cd';
                    """,
                CompliantExplanation: "The value keeps both characters."),
        ]);
}
