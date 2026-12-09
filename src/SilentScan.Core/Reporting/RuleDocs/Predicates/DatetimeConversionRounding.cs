using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.Predicates;

internal static class DatetimeConversionRounding
{
    public static string RuleId => SarifRuleCatalog.DatetimeConversionRoundingRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            Converting DATETIME to integers, decimals or money, or TIME to a date and time type, rounds differently below compatibility level 130 than from level 130, at the last tick before noon and midnight and at ties.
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
        ]);
}
