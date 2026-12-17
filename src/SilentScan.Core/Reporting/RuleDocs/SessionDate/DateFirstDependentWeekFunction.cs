using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.SessionDate;

internal static class DateFirstDependentWeekFunction
{
    public static string RuleId => SarifRuleCatalog.DateFirstDependentWeekFunctionRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            `DATEPART` with the `weekday`, `dw` or `w` part, and `DATETRUNC` with the `week`, `wk` or
            `ww` part, take their day numbering and week start from the session's `DATEFIRST`. The
            connection's language sets `DATEFIRST` (7 for `us_english`, 1 for `British` and most
            European languages), so the same date gives a different weekday number, or truncates to
            a different day, depending on who connects. Oracle-confirmed on SQL Server 2022 and
            2025: for 15 May 2024, `DATEPART(weekday, d)` returns 3, 2, 1, 7, 6, 5 and 4 under
            `DATEFIRST` 1 to 7, and `DATETRUNC(week, d)` returns 13 May, 14 May, 15 May, 9 May,
            10 May, 11 May and 12 May.

            Nothing in the module's own text fixes the setting unless the module itself runs
            `SET DATEFIRST` or `SET LANGUAGE` before the call, so that case is not reported. A
            `SET DATEFIRST` run by a caller before it executes this module, or by the session
            itself, is not visible to a per-module scan and also changes the result; the finding
            therefore says the value depends on the session's `DATEFIRST` at run time, and a
            procedure's own `SET DATEFIRST` does not leak back to its caller.
            `DATEDIFF` with the week part, `DATE_BUCKET`, `DATEADD`, `DATEPART(iso_week)` and
            `DATENAME(weekday)` return the same value under every `DATEFIRST` and are not reported.
            """,
        HowToFixIt: """
            Set `DATEFIRST` explicitly before the call, or compute the value from a fixed anchor:
            `DATEDIFF(day, '19000101', d) % 7 + 1` gives a Monday-based weekday number whatever the
            session, and `DATE_BUCKET(week, 1, d)` truncates to a Monday.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A weekend filter that depends on the caller's language",
                NoncompliantSql: """
                    CREATE PROCEDURE dbo.GetWeekendOrders AS
                    BEGIN
                        SELECT OrderId FROM dbo.Orders WHERE DATEPART(weekday, OrderDate) IN (1, 7);
                    END;
                    """,
                NoncompliantExplanation: "Under us_english (DATEFIRST 7) the filter selects Sunday and Saturday; under British (DATEFIRST 1) it selects Monday and Sunday, so the same procedure returns different rows for different callers.",
                CompliantSql: """
                    CREATE PROCEDURE dbo.GetWeekendOrders AS
                    BEGIN
                        SELECT OrderId FROM dbo.Orders WHERE DATEDIFF(day, '19000101', OrderDate) % 7 IN (5, 6);
                    END;
                    """,
                CompliantExplanation: "Counting days from a Monday anchor selects Saturday and Sunday for every session."),
        ]);
}
