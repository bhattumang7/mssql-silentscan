using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class UnsizedCastCutsText
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.UnsizedCastCutsText);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            In `CAST` and `CONVERT`, `VARCHAR`, `NVARCHAR`, `CHAR`, `NCHAR`, `BINARY` and `VARBINARY` written
            without a length mean 30 characters or bytes. Longer values are cut off with no error or warning.
            """,
        HowToFixIt: """
            Write the length: `CAST(Note AS VARCHAR(200))` or `CAST(Note AS VARCHAR(MAX))`.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Unsized VARCHAR",
                NoncompliantSql: """
                    CREATE TABLE dbo.Notes (Note NVARCHAR(400) NOT NULL);
                    SELECT CAST(Note AS VARCHAR) FROM dbo.Notes;
                    """,
                NoncompliantExplanation: "Every note is cut to 30 characters.",
                CompliantSql: """
                    SELECT CAST(Note AS VARCHAR(400)) FROM dbo.Notes;
                    """,
                CompliantExplanation: "The whole note is kept."),
        ]);
}
