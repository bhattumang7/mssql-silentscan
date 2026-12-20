using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class CollateChangesCodePage
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.CollateChangesCodePage);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            COLLATE converts the bytes to the code page of the new collation.
            """,
        HowToFixIt: """
            Convert to NVARCHAR first.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Another code page",
                NoncompliantSql: """
                    SELECT @v COLLATE Polish_CI_AS;
                    """,
                NoncompliantExplanation: "The yen sign becomes Y.",
                CompliantSql: """
                    SELECT CAST(@v AS NVARCHAR(5)) COLLATE Polish_CI_AS;
                    """,
                CompliantExplanation: "The text is unchanged."),
        ]);
}
