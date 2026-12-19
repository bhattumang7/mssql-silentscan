using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ForcedSerial;

internal static class RowCountLimitForcesSerialInsert
{
    public static string RuleId => SarifRuleCatalog.ForcedSerialRuleId(ForcedSerialFindingKind.RowCountLimitForcesSerialInsert);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            `SET ROWCOUNT` adds a row limit to every data-changing statement, and the limit operator needs a
            serial plan.
            """,
        HowToFixIt: """
            Use `TOP` where a limit is needed, or run `SET ROWCOUNT 0` before the large statement.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Large load under a row limit",
                NoncompliantSql: """
                    SET ROWCOUNT 1000000;
                    INSERT INTO dbo.Target WITH (TABLOCK) SELECT Id, Grp FROM dbo.Source;
                    """,
                NoncompliantExplanation: "The insert cannot go parallel.",
                CompliantSql: """
                    SET ROWCOUNT 0;
                    INSERT INTO dbo.Target WITH (TABLOCK) SELECT Id, Grp FROM dbo.Source;
                    """,
                CompliantExplanation: "The insert is free to go parallel."),
        ]);
}
