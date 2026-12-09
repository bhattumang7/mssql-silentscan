using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class ToDateTimeOffsetRelabels
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.ToDateTimeOffsetRelabels);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            TODATETIMEOFFSET keeps the clock digits and replaces the offset. On a value that already has an offset,
            the result is a different instant.
            """,
        HowToFixIt: """
            Use SWITCHOFFSET to show the same instant in another offset.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Moving a stored time to another offset",
                NoncompliantSql: """
                    DECLARE @at DATETIMEOFFSET = '2024-01-01 10:00 +00:00';
                    SELECT TODATETIMEOFFSET(@at, '+05:00');
                    """,
                NoncompliantExplanation: "The result is 10:00 +05:00, five hours earlier than the stored instant.",
                CompliantSql: """
                    DECLARE @at DATETIMEOFFSET = '2024-01-01 10:00 +00:00';
                    SELECT SWITCHOFFSET(@at, '+05:00');
                    """,
                CompliantExplanation: "The result is 15:00 +05:00, the same instant."),
        ]);
}
