using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.Predicates;

internal static class BigintRoundLength
{
    public static string RuleId => SarifRuleCatalog.BigintRoundLengthRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            ROUND of a BIGINT to a length of -20 or lower raises an overflow error below compatibility level 130 and returns 0 from level 130.
            """,
        HowToFixIt: """
            Use a length of -19 or higher.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A bigint rounded to length -20",
                NoncompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 120;
                    GO
                    SELECT ROUND(CAST(5 AS BIGINT), -20);
                    """,
                NoncompliantExplanation: "Raises an error below level 130 and returns 0 from level 130.",
                CompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 120;
                    GO
                    SELECT ROUND(CAST(5 AS BIGINT), -19);
                    """,
                CompliantExplanation: "The result no longer depends on the database compatibility level."),
        ]);
}
