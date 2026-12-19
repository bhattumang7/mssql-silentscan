using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class SetForcePlanFreezesJoinOrder
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.SetForcePlanFreezesJoinOrder);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            With `SET FORCEPLAN ON` the optimizer keeps the written join order.
            """,
        HowToFixIt: """
            Remove the setting.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Forced join order",
                NoncompliantSql: """
                    SET FORCEPLAN ON;
                    SELECT * FROM dbo.Big b JOIN dbo.Small s ON s.Id = b.SmallId;
                    """,
                NoncompliantExplanation: "The big table is read first whatever the filters are.",
                CompliantSql: """
                    SELECT * FROM dbo.Big b JOIN dbo.Small s ON s.Id = b.SmallId;
                    """,
                CompliantExplanation: "The optimizer chooses the order."),
        ]);
}
