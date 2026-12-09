using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.Predicates;

internal static class NcciWideDmlBelow140
{
    public static string RuleId => SarifRuleCatalog.NcciWideDmlBelow140RuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            Below compatibility level 140, every INSERT, UPDATE, DELETE or MERGE on a table with a nonclustered columnstore index maintains that index through a separate wide operator branch instead of considering a narrow DML plan.
            """,
        HowToFixIt: """
            Raise the database compatibility level to 140 or higher.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "UPDATE on a table with a nonclustered columnstore index below level 140",
                NoncompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 130;
                    GO
                    UPDATE dbo.Orders SET Status = 2 WHERE Id = 1;
                    """,
                NoncompliantExplanation: "Always builds a separate wide maintenance branch for the nonclustered columnstore index.",
                CompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 140;
                    GO
                    UPDATE dbo.Orders SET Status = 2 WHERE Id = 1;
                    """,
                CompliantExplanation: "Eligible for narrow DML maintenance."),
        ]);
}
