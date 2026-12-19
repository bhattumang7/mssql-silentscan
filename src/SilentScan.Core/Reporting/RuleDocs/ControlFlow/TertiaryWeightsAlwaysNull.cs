using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class TertiaryWeightsAlwaysNull
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.TertiaryWeightsAlwaysNull);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            The call adds a sort key that is always NULL.
            """,
        HowToFixIt: """
            Remove it, or compare under a collation that has tertiary weights.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Case order that never happens",
                NoncompliantSql: """
                    SELECT Name FROM dbo.People ORDER BY Name, TERTIARY_WEIGHTS(Name);
                    """,
                NoncompliantExplanation: "The second key is NULL under most collations.",
                CompliantSql: """
                    SELECT Name FROM dbo.People ORDER BY Name COLLATE Latin1_General_100_CS_AS;
                    """,
                CompliantExplanation: "The case order comes from the collation."),
        ]);
}
