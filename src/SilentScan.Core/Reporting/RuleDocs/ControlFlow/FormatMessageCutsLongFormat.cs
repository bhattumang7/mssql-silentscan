using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class FormatMessageCutsLongFormat
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.FormatMessageCutsLongFormat);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            Long text is cut.
            """,
        HowToFixIt: """
            Concatenate or return the value directly.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Long message",
                NoncompliantSql: """
                    DECLARE @m nvarchar(max) = REPLICATE(CAST('a' AS nvarchar(max)), 3000);
                    SELECT FORMATMESSAGE(@m);
                    """,
                NoncompliantExplanation: "2047 characters come back.",
                CompliantSql: """
                    DECLARE @m nvarchar(max) = REPLICATE(CAST('a' AS nvarchar(max)), 3000);
                    SELECT @m;
                    """,
                CompliantExplanation: "The whole value is returned."),
        ]);
}
