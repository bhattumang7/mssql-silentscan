using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class ParseShiftsOffsetToHostTime
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.ParseShiftsOffsetToHostTime);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            `PARSE` converts an offset to the server time zone and then throws it away.
            """,
        HowToFixIt: """
            Parse into `DATETIMEOFFSET`, or use `CAST`.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Offset lost",
                NoncompliantSql: """
                    SELECT PARSE('2026-03-01 10:00 +05:00' AS datetime2);
                    """,
                NoncompliantExplanation: "The time changes with the server time zone.",
                CompliantSql: """
                    SELECT PARSE('2026-03-01 10:00 +05:00' AS datetimeoffset);
                    """,
                CompliantExplanation: "The instant is kept."),
        ]);
}
