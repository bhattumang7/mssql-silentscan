using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class LikeOnDateTimeDigitPattern
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.LikeOnDateTimeDigitPattern);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            `LIKE` compares text, so a `DATETIME` or `SMALLDATETIME` operand is first converted to its
            default text form, `Jan  5 2024 10:30AM`. That text always starts with a month name, so a
            pattern that starts with a digit, such as `'2024-01%'`, can never match: the query returns
            no rows and raises no error, and the matching `NOT LIKE` returns every row. A `DATE`,
            `DATETIME2` or `DATETIMEOFFSET` column converts to ISO-style text and behaves as expected.
            The month name applies to every session language except Japanese, Korean and Chinese,
            which print the month as a number (`03  5 2024 10:30AM`); under those languages a digit
            pattern can match, so the finding assumes the session does not use them.
            """,
        HowToFixIt: """
            Compare the column with a range (`col >= '20240101' AND col < '20240201'`), which is also
            index-friendly, or store the value in a `DATE` or `DATETIME2` column if text matching is
            really wanted.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "ISO date pattern against a DATETIME column",
                NoncompliantSql: """
                    CREATE TABLE dbo.Orders (OrderId INT NOT NULL, OrderedAt DATETIME NOT NULL);
                    SELECT OrderId FROM dbo.Orders WHERE OrderedAt LIKE '2024-01%';
                    """,
                NoncompliantExplanation: "OrderedAt is DATETIME, so it is compared as 'Jan  5 2024 ...' and no row can match.",
                CompliantSql: """
                    SELECT OrderId FROM dbo.Orders WHERE OrderedAt >= '20240101' AND OrderedAt < '20240201';
                    """,
                CompliantExplanation: "A range comparison uses the date value, not its text."),
        ]);
}
