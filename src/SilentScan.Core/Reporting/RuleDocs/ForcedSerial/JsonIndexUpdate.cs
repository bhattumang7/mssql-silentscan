using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ForcedSerial;

internal static class JsonIndexUpdate
{
    public static string RuleId => SarifRuleCatalog.ForcedSerialRuleId(ForcedSerialFindingKind.JsonIndexUpdate);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            SQL Server cannot maintain a JSON index in parallel. Any `UPDATE` that writes the indexed column
            gets a serial plan for the whole statement. How much that costs depends on how many rows it updates.
            """,
        HowToFixIt: """
            For large updates, disable the JSON index and rebuild it afterwards.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Bulk update of an indexed JSON column",
                NoncompliantSql: """
                    CREATE TABLE dbo.Docs (Id INT NOT NULL PRIMARY KEY, Body JSON NOT NULL);
                    CREATE JSON INDEX IX_Docs_Body ON dbo.Docs (Body);
                    GO
                    UPDATE dbo.Docs SET Body = JSON_OBJECT('state': 'archived');
                    """,
                NoncompliantExplanation: "The index on Body keeps the update serial.",
                CompliantSql: """
                    ALTER INDEX IX_Docs_Body ON dbo.Docs DISABLE;
                    UPDATE dbo.Docs SET Body = JSON_OBJECT('state': 'archived');
                    ALTER INDEX IX_Docs_Body ON dbo.Docs REBUILD;
                    """,
                CompliantExplanation: "The update itself can run in parallel."),
        ]);
}
