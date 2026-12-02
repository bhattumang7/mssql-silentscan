using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class DynamicSetHasNoEffect
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.DynamicSetHasNoEffect);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            A `SET` option changed inside `EXEC('...')` or `sp_executesql` is put back when the dynamic
            batch ends. `EXEC('SET DATEFIRST 3')` leaves `@@DATEFIRST` at 7 for the caller, and
            `sp_executesql N'SET DATEFORMAT dmy'` does not change how later date literals are read.
            The statement runs without error and does nothing.
            """,
        HowToFixIt: """
            Issue the `SET` statement directly, or put it in the same dynamic string as the statements
            that depend on it.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "SET inside dynamic SQL",
                NoncompliantSql: """
                    EXEC ('SET DATEFIRST 3');
                    SELECT DATEPART(WEEKDAY, GETDATE());
                    """,
                NoncompliantExplanation: "The setting ends with the dynamic batch, so the SELECT still uses the previous DATEFIRST.",
                CompliantSql: """
                    SET DATEFIRST 3;
                    SELECT DATEPART(WEEKDAY, GETDATE());
                    """,
                CompliantExplanation: "The setting is applied in the caller's own scope."),
        ]);
}
