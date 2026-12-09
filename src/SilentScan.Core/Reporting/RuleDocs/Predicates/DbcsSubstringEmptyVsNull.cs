using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.Predicates;

internal static class DbcsSubstringEmptyVsNull
{
    public static string RuleId => SarifRuleCatalog.DbcsSubstringEmptyVsNullRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            On a varchar value in a double-byte character set (code pages 932, 936, 949 or 950), SUBSTRING past the end of the string returns NULL below compatibility level 110 and an empty string from level 110.
            """,
        HowToFixIt: """
            Check LEN(...) before calling SUBSTRING, or store the value as nvarchar when consistent empty-string behavior is needed.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "SUBSTRING on a DBCS varchar column",
                NoncompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 100;
                    GO
                    SELECT SUBSTRING(Name, 50, 5) FROM dbo.Items;
                    """,
                NoncompliantExplanation: "Returns NULL when Name is shorter than 50 characters below level 110, and '' from level 110.",
                CompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 100;
                    GO
                    SELECT CASE WHEN LEN(Name) >= 50 THEN SUBSTRING(Name, 50, 5) ELSE '' END FROM dbo.Items;
                    """,
                CompliantExplanation: "Always returns an empty string when the start position is past the end."),
        ]);
}
