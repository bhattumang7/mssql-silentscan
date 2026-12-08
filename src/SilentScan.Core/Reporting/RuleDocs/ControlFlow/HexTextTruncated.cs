using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class HexTextTruncated
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.HexTextTruncated);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            `CONVERT` with style 1 or 2 writes two characters for every byte (style 1 adds `0x`). A character target
            shorter than that keeps only the start of the text and raises no error, so a stored hash or key is cut
            and different values can collide.
            """,
        HowToFixIt: """
            Declare the target with two characters per byte, plus two for style 1.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A SHA-256 hex string cut in half",
                NoncompliantSql: """
                    CREATE TABLE dbo.Files (Name NVARCHAR(100) NOT NULL);
                    SELECT CONVERT(VARCHAR(32), HASHBYTES('SHA2_256', Name), 2) FROM dbo.Files;
                    """,
                NoncompliantExplanation: "The hash needs 64 characters; half of it is dropped.",
                CompliantSql: """
                    SELECT CONVERT(VARCHAR(64), HASHBYTES('SHA2_256', Name), 2) FROM dbo.Files;
                    """,
                CompliantExplanation: "All 64 characters fit."),
        ]);
}
