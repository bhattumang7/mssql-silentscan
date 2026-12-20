using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ForcedSerial;

internal static class MemoryOptimizedReadBelowParallelLevel
{
    public static string RuleId => SarifRuleCatalog.ForcedSerialRuleId(ForcedSerialFindingKind.MemoryOptimizedReadBelowParallelLevel);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            Below compatibility level 130, reading a memory-optimized table gives the whole statement a serial plan.
            """,
        HowToFixIt: """
            Raise the compatibility level to 130 or higher.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Aggregating a memory-optimized table at level 120",
                NoncompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 120;
                    GO
                    SELECT Grp, COUNT(*) FROM dbo.Sessions GROUP BY Grp;
                    """,
                NoncompliantExplanation: "The statement runs on one core.",
                CompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 160;
                    GO
                    SELECT Grp, COUNT(*) FROM dbo.Sessions GROUP BY Grp;
                    """,
                CompliantExplanation: "The statement can run in parallel."),
        ]);
}
