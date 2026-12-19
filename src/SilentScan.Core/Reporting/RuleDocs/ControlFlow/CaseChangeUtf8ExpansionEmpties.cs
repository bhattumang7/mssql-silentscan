using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class CaseChangeUtf8ExpansionEmpties
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.CaseChangeUtf8ExpansionEmpties);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            In a UTF-8 collation some characters take more bytes after `UPPER` or `LOWER`. If the result of a
            non-`MAX` `CHAR` or `VARCHAR` value would be longer than 8000 bytes, SQL Server returns an empty
            string instead, with no error or warning. Whether it happens depends on the stored text.
            """,
        HowToFixIt: """
            Convert to `VARCHAR(MAX)` before changing case: `LOWER(CAST(Note AS VARCHAR(MAX)))`.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Lower-casing a wide UTF-8 column",
                NoncompliantSql: """
                    CREATE TABLE dbo.Notes (Note VARCHAR(8000) COLLATE Latin1_General_100_CI_AS_SC_UTF8 NOT NULL);
                    SELECT LOWER(Note) FROM dbo.Notes;
                    """,
                NoncompliantExplanation: "A long note with characters that grow when lower-cased comes back empty.",
                CompliantSql: """
                    SELECT LOWER(CAST(Note AS VARCHAR(MAX))) FROM dbo.Notes;
                    """,
                CompliantExplanation: "A MAX value keeps the whole result."),
        ]);
}
