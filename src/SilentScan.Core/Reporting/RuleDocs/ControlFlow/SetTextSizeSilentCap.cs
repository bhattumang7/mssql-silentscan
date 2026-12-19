using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class SetTextSizeSilentCap
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.SetTextSizeSilentCap);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            `SET TEXTSIZE 0` reads like "no limit" but restores the 4096-byte default, so long values returned
            by later queries are cut off with no error.
            """,
        HowToFixIt: """
            Use `SET TEXTSIZE -1` for no limit.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Zero restores the default",
                NoncompliantSql: """
                    SET TEXTSIZE 0;
                    SELECT REPLICATE(CAST('a' AS VARCHAR(MAX)), 10000);
                    """,
                NoncompliantExplanation: "Only 4096 characters are returned.",
                CompliantSql: """
                    SET TEXTSIZE -1;
                    SELECT REPLICATE(CAST('a' AS VARCHAR(MAX)), 10000);
                    """,
                CompliantExplanation: "The whole value is returned."),
        ]);
}
