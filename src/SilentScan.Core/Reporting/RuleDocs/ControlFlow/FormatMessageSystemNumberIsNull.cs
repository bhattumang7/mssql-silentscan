using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class FormatMessageSystemNumberIsNull
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.FormatMessageSystemNumberIsNull);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            System messages are not available to `FORMATMESSAGE`.
            """,
        HowToFixIt: """
            Pass a format string or a user message number.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "System message number",
                NoncompliantSql: """
                    SELECT FORMATMESSAGE(208, 'dbo.T');
                    """,
                NoncompliantExplanation: "The result is NULL.",
                CompliantSql: """
                    SELECT FORMATMESSAGE('Invalid object name %s.', 'dbo.T');
                    """,
                CompliantExplanation: "The text is built."),
        ]);
}
