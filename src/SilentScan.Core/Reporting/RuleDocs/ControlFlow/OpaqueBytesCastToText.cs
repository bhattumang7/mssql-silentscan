using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class OpaqueBytesCastToText
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.OpaqueBytesCastToText);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            Converting a hash, ciphertext or row version to a character type without a style does not spell the bytes
            out in hexadecimal. The bytes are reinterpreted as characters, producing unreadable text whose value
            depends on the code page, and comparisons against a hex string never match.
            """,
        HowToFixIt: """
            Use CONVERT with style 2 (or 1) to get the hexadecimal text; convert a row version to VARBINARY(8) first.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A hash stored as raw characters",
                NoncompliantSql: """
                    CREATE TABLE dbo.Files (Name NVARCHAR(100) NOT NULL);
                    SELECT CAST(HASHBYTES('SHA2_256', Name) AS VARCHAR(64)) FROM dbo.Files;
                    """,
                NoncompliantExplanation: "The result is 32 arbitrary characters, not 64 hex digits.",
                CompliantSql: """
                    SELECT CONVERT(VARCHAR(64), HASHBYTES('SHA2_256', Name), 2) FROM dbo.Files;
                    """,
                CompliantExplanation: "Style 2 returns the hex text."),
        ]);
}
