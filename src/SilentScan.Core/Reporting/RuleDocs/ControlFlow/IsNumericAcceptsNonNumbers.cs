using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class IsNumericAcceptsNonNumbers
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.IsNumericAcceptsNonNumbers);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            ISNUMERIC returns 1 for strings such as a currency sign, a lone period, a comma or a plus sign. A filter
            built on it keeps rows that are not numbers.
            """,
        HowToFixIt: """
            Use TRY_CONVERT to the type that is needed and test the result for NULL.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Keeping only numeric codes",
                NoncompliantSql: """
                    SELECT Code FROM dbo.Parts WHERE ISNUMERIC(Code) = 1;
                    """,
                NoncompliantExplanation: "A code of $ or . is returned.",
                CompliantSql: """
                    SELECT Code FROM dbo.Parts WHERE TRY_CONVERT(DECIMAL(18, 0), Code) IS NOT NULL;
                    """,
                CompliantExplanation: "Only convertible codes are returned."),
        ]);
}
