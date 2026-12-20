using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ForcedSerial;

internal static class MemoryOptimizedModification
{
    public static string RuleId => SarifRuleCatalog.ForcedSerialRuleId(ForcedSerialFindingKind.MemoryOptimizedModification);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            A statement that writes a memory-optimized table cannot use a parallel plan, so an expensive
            join or aggregate feeding it runs on one thread.
            """,
        HowToFixIt: """
            Stage the expensive result in a temporary table, then write it to the memory-optimized table.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Aggregate loaded into a memory-optimized table",
                NoncompliantSql: """
                    INSERT INTO dbo.SessionTotals (Id, Total) SELECT Id, SUM(Amount) FROM dbo.Sales GROUP BY Id;
                    """,
                NoncompliantExplanation: "The aggregate runs serial.",
                CompliantSql: """
                    SELECT Id, SUM(Amount) AS Total INTO #t FROM dbo.Sales GROUP BY Id;
                    INSERT INTO dbo.SessionTotals (Id, Total) SELECT Id, Total FROM #t;
                    """,
                CompliantExplanation: "The aggregate can run in parallel."),
        ]);
}
