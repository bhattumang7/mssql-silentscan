using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class BulkInsertSkipsTriggers
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.BulkInsertSkipsTriggers);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            BULK INSERT does not fire the table's insert triggers unless FIRE_TRIGGERS is given. Auditing or derived
            data kept by the trigger silently misses the loaded rows.
            """,
        HowToFixIt: """
            Add FIRE_TRIGGERS, or do the trigger's work explicitly after the load.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Loading a table that has a trigger",
                NoncompliantSql: """
                    BULK INSERT dbo.Orders FROM 'orders.csv';
                    """,
                NoncompliantExplanation: "The insert trigger on dbo.Orders does not run.",
                CompliantSql: """
                    BULK INSERT dbo.Orders FROM 'orders.csv' WITH (FIRE_TRIGGERS);
                    """,
                CompliantExplanation: "The trigger runs for the loaded rows."),
        ]);
}
