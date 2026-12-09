using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class TrailingSpaceSeparatorCutByLen
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.TrailingSpaceSeparatorCutByLen);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            LEN does not count trailing spaces. Removing a separator such as a comma and a space with
            LEFT(@s, LEN(@s) - 2) therefore also removes the last character of the data.
            """,
        HowToFixIt: """
            Measure with DATALENGTH, or put the separator first and remove it with STUFF.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Trimming the last separator of a list",
                NoncompliantSql: """
                    DECLARE @list VARCHAR(100) = 'apple, ';
                    SELECT LEFT(@list, LEN(@list) - 2);
                    """,
                NoncompliantExplanation: "The result is appl.",
                CompliantSql: """
                    DECLARE @list VARCHAR(100) = 'apple, ';
                    SELECT LEFT(@list, DATALENGTH(@list) - 2);
                    """,
                CompliantExplanation: "The result is apple."),
        ]);
}
