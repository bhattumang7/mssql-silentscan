using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class GeographyBufferIgnored
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.GeographyBufferIgnored);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            The buffer is silently skipped.
            """,
        HowToFixIt: """
            Use a larger distance.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Tiny buffer",
                NoncompliantSql: """
                    SELECT geography::Point(47, -122, 4326).STBuffer(0.005);
                    """,
                NoncompliantExplanation: "The result is the input point.",
                CompliantSql: """
                    SELECT geography::Point(47, -122, 4326).STBuffer(1);
                    """,
                CompliantExplanation: "A polygon is returned."),
        ]);
}
