using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class FormatMessageSpecifierTypeMismatch
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.FormatMessageSpecifierTypeMismatch);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            `FORMATMESSAGE` does not raise on a type mismatch; the caller gets error text as data.
            """,
        HowToFixIt: """
            Match each specifier to its argument type.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "BIGINT with %d",
                NoncompliantSql: """
                    DECLARE @n bigint = 5;
                    SELECT FORMATMESSAGE('id %d', @n);
                    """,
                NoncompliantExplanation: "The result is an error message.",
                CompliantSql: """
                    DECLARE @n bigint = 5;
                    SELECT FORMATMESSAGE('id %I64d', @n);
                    """,
                CompliantExplanation: "The result is id 5."),
        ]);
}
