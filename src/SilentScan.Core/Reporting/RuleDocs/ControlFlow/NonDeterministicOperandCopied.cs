using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class NonDeterministicOperandCopied
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.NonDeterministicOperandCopied);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            `x IN (a, b, c)` is rewritten into `x = a OR x = b OR x = c`, and `x BETWEEN a AND b` into
            `x >= a AND x <= b`, with a copy of `x` in every comparison. When `x` calls `NEWID` or
            `CRYPT_GEN_RANDOM` and depends on the row, each copy draws its own random value, so the
            predicate no longer tests one value. `ABS(CHECKSUM(NEWID(), Id)) % 3 IN (0, 1, 2)` keeps
            only about 70 percent of the rows, though every possible value is listed.

            `NULLIF` copies its first argument the same way, so the value it tests is not the value it returns.
            """,
        HowToFixIt: """
            Compute the random value once, in a derived table or `CROSS APPLY`, and test that column.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Random sample with IN",
                NoncompliantSql: """
                    SELECT Id FROM dbo.Items WHERE ABS(CHECKSUM(NEWID(), Id)) % 10 IN (0, 1);
                    """,
                NoncompliantExplanation: "Each comparison draws a new value, so about 36 percent of the rows are returned instead of 20.",
                CompliantSql: """
                    SELECT i.Id FROM dbo.Items AS i
                    CROSS APPLY (SELECT ABS(CHECKSUM(NEWID(), i.Id)) % 10 AS Bucket) AS r
                    WHERE r.Bucket IN (0, 1);
                    """,
                CompliantExplanation: "The bucket is computed once per row and tested twice."),
        ]);
}
