using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ForcedSerial;

internal static class InsertBelowParallelInsertLevel
{
    public static string RuleId => SarifRuleCatalog.ForcedSerialRuleId(ForcedSerialFindingKind.InsertBelowParallelInsertLevel);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            A bulk load into a heap that takes a table lock can insert in parallel, but only from
            compatibility level 130. Below that level the optimizer keeps the insert operator in a
            serial zone above the Gather Streams, so the whole load is limited by one thread even
            when the query feeding it runs in parallel.

            Checked on SQL Server 2022 and 2025: the same INSERT ... SELECT with TABLOCK into a heap
            plans a serial insert at level 120 and a parallel insert at level 130. Without TABLOCK, or
            into a table that has an index, the insert stays serial at either level.
            """,
        HowToFixIt: """
            Raise the database compatibility level to 130 or higher, or accept the serial insert.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A table-locked load into a heap at an old compatibility level",
                NoncompliantSql: """
                    CREATE TABLE dbo.Archive (Id INT NOT NULL, Payload CHAR(50) NOT NULL);

                    INSERT INTO dbo.Archive WITH (TABLOCK)
                    SELECT a.Id, a.Payload FROM dbo.Orders AS a JOIN dbo.Orders AS b ON a.Id = b.Id;
                    """,
                NoncompliantExplanation: "At compatibility level 120 the insert runs serially above the parallel read.",
                CompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 130;
                    """,
                CompliantExplanation: "From level 130 the same statement inserts in parallel."),
        ]);
}
