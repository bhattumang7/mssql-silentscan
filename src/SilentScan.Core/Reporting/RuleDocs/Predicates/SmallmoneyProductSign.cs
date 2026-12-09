using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.Predicates;

internal static class SmallmoneyProductSign
{
    public static string RuleId => SarifRuleCatalog.SmallmoneyProductSignRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            Multiplying two SMALLMONEY values can return -0.0001 for a tiny positive product below compatibility level 130; from level 130 it returns 0.0001.
            """,
        HowToFixIt: """
            Cast one operand to MONEY or DECIMAL before multiplying.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A tiny smallmoney product",
                NoncompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 120;
                    GO
                    SELECT CAST(0.0100 AS SMALLMONEY) * CAST(0.0099 AS SMALLMONEY);
                    """,
                NoncompliantExplanation: "Returns -0.0001 below level 130 and 0.0001 from level 130.",
                CompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 120;
                    GO
                    SELECT CAST(0.0100 AS MONEY) * CAST(0.0099 AS SMALLMONEY);
                    """,
                CompliantExplanation: "The result no longer depends on the database compatibility level."),
        ]);
}
