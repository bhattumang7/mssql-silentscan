using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class HashBytesUnknownAlgorithm
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.HashBytesUnknownAlgorithm);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            `HASHBYTES` accepts only the algorithm names MD2, MD4, MD5, SHA, SHA1, SHA2_256 and SHA2_512. Any other name,
            such as `SHA256`, `SHA-256` or `SHA2_384`, returns NULL with no error, so a stored hash is empty and
            hashes that should differ all compare as unknown.
            """,
        HowToFixIt: """
            Spell the algorithm as SHA2_256 or SHA2_512.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A misspelled algorithm name",
                NoncompliantSql: """
                    CREATE TABLE dbo.Accounts (Email NVARCHAR(200) NOT NULL);
                    SELECT HASHBYTES('SHA256', Email) FROM dbo.Accounts;
                    """,
                NoncompliantExplanation: "Every row gets NULL instead of a hash.",
                CompliantSql: """
                    SELECT HASHBYTES('SHA2_256', Email) FROM dbo.Accounts;
                    """,
                CompliantExplanation: "SHA2_256 is an accepted name."),
        ]);
}
