using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class EmptyStringComparedAsZero
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.EmptyStringComparedAsZero);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            An empty string compared with a number becomes 0, and compared with a date becomes 1900-01-01. A test
            written to find blank values matches those real values instead.
            """,
        HowToFixIt: """
            Test for NULL, or compare with the value that is meant.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Looking for blank quantities",
                NoncompliantSql: """
                    SELECT * FROM dbo.Stock WHERE Quantity = '';
                    """,
                NoncompliantExplanation: "Rows with a quantity of 0 are returned.",
                CompliantSql: """
                    SELECT * FROM dbo.Stock WHERE Quantity IS NULL;
                    """,
                CompliantExplanation: "Only missing quantities are returned."),
        ]);
}
