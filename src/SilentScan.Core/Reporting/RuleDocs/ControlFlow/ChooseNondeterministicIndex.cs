using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class ChooseNondeterministicIndex
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.ChooseNondeterministicIndex);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            `CHOOSE` is expanded into one comparison per choice, and the index expression is copied into
            each of them. With `NEWID()`, `CRYPT_GEN_RANDOM` or `RAND()` the index is drawn again for
            every copy, so none of the comparisons may match and the result is `NULL` for a share of
            the rows (about a third with three choices).
            """,
        HowToFixIt: """
            Compute the index once, in a derived table, a CROSS APPLY or a variable, and pass that
            column to `CHOOSE`.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Random pick with CHOOSE",
                NoncompliantSql: """
                    SELECT CHOOSE(ABS(CHECKSUM(NEWID())) % 3 + 1, 'a', 'b', 'c') FROM dbo.Items;
                    """,
                NoncompliantExplanation: "The random index is evaluated separately for each choice, so some rows get NULL.",
                CompliantSql: """
                    SELECT CHOOSE(r.Pick, 'a', 'b', 'c')
                    FROM dbo.Items AS i
                    CROSS APPLY (SELECT ABS(CHECKSUM(NEWID())) % 3 + 1 AS Pick) AS r;
                    """,
                CompliantExplanation: "The index is a column of a derived table, so every comparison sees the same value."),
        ]);
}
