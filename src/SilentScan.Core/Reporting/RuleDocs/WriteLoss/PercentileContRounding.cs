using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.WriteLoss;

internal static class PercentileContRounding
{
    public static string RuleId => SarifRuleCatalog.WriteLossPercentileContRoundingRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            PERCENTILE_CONT always computes in floating point and returns FLOAT, whatever the type of the
            ordered column. A BIGINT, MONEY or wide DECIMAL value with more than about 15 significant digits
            comes back rounded, with no error.
            """,
        HowToFixIt: """
            Use PERCENTILE_DISC, which returns an actual value of the column, or compute the midpoint from two
            PERCENTILE_DISC results in DECIMAL when an interpolated value is required.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Median of a large identifier or amount",
                NoncompliantSql: """
                    CREATE TABLE dbo.Ledger (Amount BIGINT NOT NULL);
                    GO
                    SELECT DISTINCT PERCENTILE_CONT(0.5) WITHIN GROUP (ORDER BY Amount) OVER () FROM dbo.Ledger;
                    """,
                NoncompliantExplanation: "9007199254740993 is returned as 9007199254740992.",
                CompliantSql: """
                    CREATE TABLE dbo.Ledger (Amount BIGINT NOT NULL);
                    GO
                    SELECT DISTINCT PERCENTILE_DISC(0.5) WITHIN GROUP (ORDER BY Amount) OVER () FROM dbo.Ledger;
                    """,
                CompliantExplanation: "The stored value is returned exactly."),
        ]);
}
