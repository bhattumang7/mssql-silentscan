using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class DateTimeFloorByIntegerCast
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.DateTimeFloorByIntegerCast);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            Casting a `DATETIME` or `SMALLDATETIME` to `INT` rounds to the nearest day instead of
            truncating, so a time at or after 12:00 gives the next day's number. The old idiom
            `CAST(CAST(OrderedAt AS INT) AS DATETIME)` therefore returns the next date for every
            afternoon value (`2024-03-05 12:00:00.003` becomes `2024-03-06`) and the right date for
            mornings, which hides the bug in casual testing.

            The same happens when the value is a variable, `GETDATE()` or any other `DATETIME`
            expression, and when the rounded number is added to day zero with
            `DATEADD(DAY, CAST(OrderedAt AS INT), 0)`.
            """,
        HowToFixIt: """
            Use `CAST(OrderedAt AS DATE)`, or `DATEADD(DAY, DATEDIFF(DAY, 0, OrderedAt), 0)` when the
            result must stay a `DATETIME`.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Floor to the date through INT",
                NoncompliantSql: """
                    CREATE TABLE dbo.Orders (OrderedAt DATETIME NOT NULL);
                    SELECT CAST(CAST(OrderedAt AS INT) AS DATETIME) FROM dbo.Orders;
                    """,
                NoncompliantExplanation: "Orders placed after noon are moved to the next day.",
                CompliantSql: """
                    SELECT DATEADD(DAY, DATEDIFF(DAY, 0, OrderedAt), 0) FROM dbo.Orders;
                    """,
                CompliantExplanation: "DATEDIFF counts day boundaries, so the time of day never changes the date."),
        ]);
}
