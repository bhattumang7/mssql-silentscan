using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.Predicates;

internal static class DatetimeSubsecondPart
{
    public static string RuleId => SarifRuleCatalog.DatetimeSubsecondPartRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            DATEPART and DATEDIFF in milliseconds, microseconds or nanoseconds on a DATETIME round below compatibility level 130 and use the exact value from level 130, so .007 gives 7 below and 6 from level 130.
            """,
        HowToFixIt: """
            Convert the value to DATETIME2(3) or finer before the call.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Milliseconds of a DATETIME value",
                NoncompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 120;
                    GO
                    SELECT DATEPART(millisecond, CAST('2020-01-01 00:00:00.007' AS DATETIME));
                    """,
                NoncompliantExplanation: "Returns 7 below level 130 and 6 from level 130.",
                CompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 120;
                    GO
                    SELECT DATEPART(millisecond, CAST('2020-01-01 00:00:00.007' AS DATETIME2(3)));
                    """,
                CompliantExplanation: "The result no longer depends on the database compatibility level."),
        ]);
}
