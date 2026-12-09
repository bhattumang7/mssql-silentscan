using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.Predicates;

internal static class StringBitSignOrSpace
{
    public static string RuleId => SarifRuleCatalog.StringBitSignOrSpaceRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            A string with leading spaces or a sign converted to BIT fails below compatibility level 130 and succeeds from level 130.
            """,
        HowToFixIt: """
            Trim the string and remove the sign before converting.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A signed string converted to bit",
                NoncompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 120;
                    GO
                    SELECT CAST('-1' AS BIT);
                    """,
                NoncompliantExplanation: "Fails below level 130 and returns 1 from level 130.",
                CompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 120;
                    GO
                    SELECT CAST('1' AS BIT);
                    """,
                CompliantExplanation: "The result no longer depends on the database compatibility level."),
        ]);
}
