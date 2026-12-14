using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.Predicates;

internal static class DatetimeConversionRounding
{
    public static string RuleId => SarifRuleCatalog.DatetimeConversionRoundingRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            Converting DATETIME to integers, decimals or money, TIME to a date and time type, or a float, decimal or money value to DATETIME, rounds differently below compatibility level 130 than from level 130. A number converted to DATETIME is cut to a whole 1/300 second tick below level 130 and rounded from level 130, and a fraction of a day such as 0.1 that is exactly 2592000 ticks in decimal can come out one tick (3.33 ms) early because the double sits just below it. For a column, variable or parameter the difference depends on the stored values.
            """,
        HowToFixIt: """
            Convert through DATETIME2, or take the date part first.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A DATETIME converted to an integer",
                NoncompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 120;
                    GO
                    SELECT CAST(CAST('2020-01-01 11:59:59.997' AS DATETIME) AS INT);
                    """,
                NoncompliantExplanation: "Returns 43830 below level 130 and 43829 from level 130.",
                CompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 120;
                    GO
                    SELECT DATEDIFF(day, 0, CAST('2020-01-01 11:59:59.997' AS DATETIME));
                    """,
                CompliantExplanation: "The result no longer depends on the database compatibility level."),
            new RuleDocExample(
                Title: "A number converted to DATETIME",
                NoncompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 120;
                    GO
                    SELECT CAST(CAST(45000.1 AS FLOAT) AS DATETIME);
                    """,
                NoncompliantExplanation: "Returns 2023-03-17 02:23:59.997 below level 130 and 2023-03-17 02:24:00.000 from level 130.",
                CompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 120;
                    GO
                    SELECT DATEADD(minute, 144, CAST('2023-03-17' AS DATETIME));
                    """,
                CompliantExplanation: "Adding whole minutes, seconds or milliseconds to a date gives the same value at every level."),
        ]);
}
