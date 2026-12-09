using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class RandSameForEveryRow
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.RandSameForEveryRow);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            RAND() without a per-row argument is evaluated once for the whole query. Ordering by it does not shuffle,
            and every row of a SELECT or UPDATE receives the same number.
            """,
        HowToFixIt: """
            Use NEWID() to order randomly, or seed per row with RAND(CHECKSUM(NEWID())).
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Picking random rows",
                NoncompliantSql: """
                    SELECT TOP (5) * FROM dbo.Prizes ORDER BY RAND();
                    """,
                NoncompliantExplanation: "The same rows come back every time.",
                CompliantSql: """
                    SELECT TOP (5) * FROM dbo.Prizes ORDER BY NEWID();
                    """,
                CompliantExplanation: "Each row gets its own value."),
        ]);
}
