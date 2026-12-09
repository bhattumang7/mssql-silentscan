using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.Predicates;

internal static class FloatToDecimalDigits
{
    public static string RuleId => SarifRuleCatalog.FloatToDecimalDigitsRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            A FLOAT converted to a DECIMAL of 18 or more digits keeps at most 17 significant digits below compatibility level 130 and the exact binary value from level 130.
            """,
        HowToFixIt: """
            Convert to a DECIMAL of fewer than 18 digits, or store exact values in a DECIMAL column.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A float converted to a wide decimal",
                NoncompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 120;
                    GO
                    SELECT CAST(CAST(0.1 AS FLOAT) AS DECIMAL(38, 20));
                    """,
                NoncompliantExplanation: "Returns .10000000000000000000 below level 130 and .10000000000000000555 from level 130.",
                CompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 120;
                    GO
                    SELECT CAST(CAST(0.1 AS FLOAT) AS DECIMAL(17, 10));
                    """,
                CompliantExplanation: "The result no longer depends on the database compatibility level."),
        ]);
}
