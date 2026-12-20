using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class TryParseDecimalOverPrecision
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.TryParseDecimalOverPrecision);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            `TRY_PARSE` returns NULL for a decimal string of more than 38 digits, counting trailing zeros after the decimal point, even when
            the value fits the target. `TRY_CAST` rounds it to the target scale instead, so the NULL silently replaces a valid number.
            """,
        HowToFixIt: """
            Use `TRY_CAST` or `TRY_CONVERT`, which accept the extra digits.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A number with too many digits for TRY_PARSE",
                NoncompliantSql: """
                    SELECT TRY_PARSE('1.234567890123456789012345678901234567890' AS decimal(10,4));
                    """,
                NoncompliantExplanation: "NULL comes back.",
                CompliantSql: """
                    SELECT TRY_CAST('1.234567890123456789012345678901234567890' AS decimal(10,4));
                    """,
                CompliantExplanation: "1.2346 comes back."),
        ]);
}
