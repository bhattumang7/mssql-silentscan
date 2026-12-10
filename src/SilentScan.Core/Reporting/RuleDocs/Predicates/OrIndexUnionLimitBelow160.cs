using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.Predicates;

internal static class OrIndexUnionLimitBelow160
{
    public static string RuleId => SarifRuleCatalog.OrIndexUnionLimitBelow160RuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            Below compatibility level 160 (without query optimizer hotfixes), the optimizer skips index-union plans when an OR or IN predicate has more than 64 arms. From level 160, up to 100 arms are eligible.
            """,
        HowToFixIt: """
            Raise compatibility level to 160+, enable query optimizer hotfixes, or join against a table-valued parameter or temporary table of keys.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "70-arm OR predicate below compatibility level 160",
                NoncompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 150;
                    GO
                    SELECT Id FROM dbo.Orders WHERE A = 1 OR B = 2 OR A = 3;
                    """,
                NoncompliantExplanation: "Exceeds the 64-arm index-union limit and falls back to a scan.",
                CompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 160;
                    GO
                    SELECT Id FROM dbo.Orders WHERE A = 1 OR B = 2 OR A = 3;
                    """,
                CompliantExplanation: "Eligible for index union up to 100 arms."),
        ]);
}
