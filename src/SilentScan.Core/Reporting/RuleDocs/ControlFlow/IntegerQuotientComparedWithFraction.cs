using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class IntegerQuotientComparedWithFraction
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.IntegerQuotientComparedWithFraction);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            Dividing two integers cuts the fraction. Comparing that quotient with a value such as 0.5 compares the cut
            number, so rows whose exact ratio satisfies the condition are silently left out.
            """,
        HowToFixIt: """
            Make one operand fractional before dividing, for example multiply it by 1.0.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A success ratio above one half",
                NoncompliantSql: """
                    CREATE TABLE dbo.Runs (Hits INT NOT NULL, Tries INT NOT NULL);
                    SELECT * FROM dbo.Runs WHERE Hits / Tries > 0.5;
                    """,
                NoncompliantExplanation: "3 of 4 divides to 0 and is excluded.",
                CompliantSql: """
                    SELECT * FROM dbo.Runs WHERE Hits * 1.0 / Tries > 0.5;
                    """,
                CompliantExplanation: "The ratio keeps its fraction."),
        ]);
}
