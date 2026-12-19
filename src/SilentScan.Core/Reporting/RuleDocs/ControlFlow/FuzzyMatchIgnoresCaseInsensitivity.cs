using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class FuzzyMatchIgnoresCaseInsensitivity
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.FuzzyMatchIgnoresCaseInsensitivity);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            The fuzzy string functions ignore the case-insensitivity of the collation.
            """,
        HowToFixIt: """
            Wrap both arguments in `UPPER`.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Case counted as an edit",
                NoncompliantSql: """
                    SELECT EDIT_DISTANCE(Name, 'ABC') FROM dbo.People;
                    """,
                NoncompliantExplanation: "A value of abc scores 3 although the collation treats it as equal.",
                CompliantSql: """
                    SELECT EDIT_DISTANCE(UPPER(Name), UPPER('ABC')) FROM dbo.People;
                    """,
                CompliantExplanation: "The score is 0."),
        ]);
}
