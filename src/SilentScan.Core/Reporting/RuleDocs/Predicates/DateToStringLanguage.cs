using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.Predicates;

internal static class DateToStringLanguage
{
    public static string RuleId => SarifRuleCatalog.DateToStringLanguageRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            Below compatibility level 120, converting a date value to text with a month-name style always formats English month abbreviations. From level 120, the session language is used.
            """,
        HowToFixIt: """
            Use a numeric style such as 23 (yyyy-mm-dd) or 112 (yyyymmdd), or FORMAT with an explicit culture.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Converting a date with a month-name style",
                NoncompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 110;
                    GO
                    SELECT CONVERT(VARCHAR(20), CAST('2020-03-15' AS DATE), 106);
                    """,
                NoncompliantExplanation: "Always formats English month names below level 120, but uses the session language from level 120.",
                CompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 110;
                    GO
                    SELECT CONVERT(VARCHAR(20), CAST('2020-03-15' AS DATE), 23);
                    """,
                CompliantExplanation: "Numeric ISO style 23 produces the same string in every language and level."),
        ]);
}
