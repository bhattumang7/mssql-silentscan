using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ForcedSerial;

internal static class TablockInsertBlocked
{
    public static string RuleId => SarifRuleCatalog.ForcedSerialRuleId(ForcedSerialFindingKind.TablockInsertBlocked);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            TABLOCK is normally written to let a load into a heap insert in parallel. A nonclustered index or
            an enabled trigger on the target keeps the insert in a serial zone, so the hint buys no
            parallelism. Whether the difference matters depends on how much data is loaded.
            """,
        HowToFixIt: """
            For large loads, disable the nonclustered indexes and triggers for the load and rebuild or enable
            them afterwards, or load into a bare staging heap first.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A bulk load into an indexed heap",
                NoncompliantSql: """
                    CREATE TABLE dbo.Stage (Id INT NOT NULL);
                    CREATE INDEX IX_Stage ON dbo.Stage (Id);
                    GO
                    INSERT INTO dbo.Stage WITH (TABLOCK) SELECT Id FROM dbo.Source;
                    """,
                NoncompliantExplanation: "The nonclustered index keeps the insert serial.",
                CompliantSql: """
                    CREATE TABLE dbo.Stage (Id INT NOT NULL);
                    GO
                    INSERT INTO dbo.Stage WITH (TABLOCK) SELECT Id FROM dbo.Source;
                    CREATE INDEX IX_Stage ON dbo.Stage (Id);
                    """,
                CompliantExplanation: "The load can insert in parallel."),
        ]);
}
