using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class DateNameLanguageDependent
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.DateNameLanguageDependent);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            Month and weekday names follow the session language.
            """,
        HowToFixIt: """
            Compare `DATEPART` numbers.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Comparing a month name",
                NoncompliantSql: """
                    SELECT * FROM dbo.Orders WHERE DATENAME(month, OrderDate) = 'May';
                    """,
                NoncompliantExplanation: "Matches nothing for a German session.",
                CompliantSql: """
                    SELECT * FROM dbo.Orders WHERE DATEPART(month, OrderDate) = 5;
                    """,
                CompliantExplanation: "Works in every language."),
        ]);
}
