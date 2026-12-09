using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class HashOfNarrowAndUnicodeTextCompared
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.HashOfNarrowAndUnicodeTextCompared);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            HASHBYTES hashes the stored bytes. The same text held as varchar and as nvarchar has different bytes,
            so the two hashes never match.
            """,
        HowToFixIt: """
            Convert one input so both are hashed as the same string type.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Matching rows by hash",
                NoncompliantSql: """
                    SELECT * FROM dbo.People WHERE HASHBYTES('SHA2_256', NarrowName) = HASHBYTES('SHA2_256', UnicodeName);
                    """,
                NoncompliantExplanation: "No row matches, even when the names are the same.",
                CompliantSql: """
                    SELECT * FROM dbo.People WHERE HASHBYTES('SHA2_256', CAST(NarrowName AS NVARCHAR(4000))) = HASHBYTES('SHA2_256', UnicodeName);
                    """,
                CompliantExplanation: "Both sides hash the same bytes."),
        ]);
}
