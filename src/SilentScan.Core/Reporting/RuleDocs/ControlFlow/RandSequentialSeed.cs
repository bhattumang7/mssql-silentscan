using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class RandSequentialSeed
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.RandSequentialSeed);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            `RAND(seed)` does not hash its seed: seeds that are close together give numbers that are close together,
            in the same order. `RAND(Id)` or `RAND(ROW_NUMBER() ...)` therefore returns a steadily rising sequence
            rather than random values, so samples, shuffles and assignments based on it follow the key order.
            """,
        HowToFixIt: """
            Use CHECKSUM(NEWID()) or CRYPT_GEN_RANDOM for a per-row random value.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Seeding RAND with the row key",
                NoncompliantSql: """
                    CREATE TABLE dbo.Items (Id INT NOT NULL);
                    SELECT Id, RAND(Id) AS Shuffle FROM dbo.Items;
                    """,
                NoncompliantExplanation: "Shuffle rises with Id, so ordering by it returns the rows in key order.",
                CompliantSql: """
                    SELECT Id, RAND(CHECKSUM(NEWID())) AS Shuffle FROM dbo.Items;
                    """,
                CompliantExplanation: "Each row draws an unrelated seed."),
        ]);
}
