using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.Predicates;

internal static class ConvertNullStyle
{
    public static string RuleId => SarifRuleCatalog.ConvertNullStyleRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            A NULL style makes CONVERT return the converted value below compatibility level 130 and NULL from level 130, with no error. Raising the database level silently turns results into NULL.
            """,
        HowToFixIt: """
            Pass the style number the conversion needs, or leave the style out.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A style parameter that can be NULL",
                NoncompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 120;
                    GO
                    SELECT CONVERT(INT, '5', NULL);
                    """,
                NoncompliantExplanation: "Returns 5 below level 130 and NULL from level 130.",
                CompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 120;
                    GO
                    SELECT CONVERT(INT, '5');
                    """,
                CompliantExplanation: "The result no longer depends on the database compatibility level."),
        ]);
}
