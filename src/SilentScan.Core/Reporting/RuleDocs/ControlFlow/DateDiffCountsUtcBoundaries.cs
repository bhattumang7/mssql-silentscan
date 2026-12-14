using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class DateDiffCountsUtcBoundaries
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.DateDiffCountsUtcBoundaries);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            DATEDIFF between DATETIMEOFFSET values counts year, quarter, month, day of year, day, week and weekday
            boundaries in UTC. DATEPART, DATETRUNC and DATEADD work on the stored local parts. When an operand has a
            non-zero offset, two values on different local days can be on the same UTC day, and the other way round,
            so the count disagrees with the dates a reader sees. No error is raised.
            """,
        HowToFixIt: """
            Cast both operands to DATETIME2 to count boundaries in the stored local time. Keep DATETIMEOFFSET operands
            only when UTC boundaries are what is wanted.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Counting local days",
                NoncompliantSql: """
                    DECLARE @a DATETIME2 = '2024-01-01 23:00', @b DATETIME2 = '2024-01-02 01:00';
                    SELECT DATEDIFF(DAY, TODATETIMEOFFSET(@a, '-05:00'), TODATETIMEOFFSET(@b, '-05:00'));
                    """,
                NoncompliantExplanation: "Both values are on the same UTC day, so the result is 0 although the local dates are one day apart.",
                CompliantSql: """
                    DECLARE @a DATETIME2 = '2024-01-01 23:00', @b DATETIME2 = '2024-01-02 01:00';
                    SELECT DATEDIFF(DAY, @a, @b);
                    """,
                CompliantExplanation: "The result is 1, the number of local day boundaries crossed."),
        ]);
}
