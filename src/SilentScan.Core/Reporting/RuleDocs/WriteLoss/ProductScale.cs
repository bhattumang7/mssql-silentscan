using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.WriteLoss;

internal static class ProductScale
{
    public static string RuleId => SarifRuleCatalog.WriteLossProductScaleRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            PRODUCT over a DECIMAL column converts the inputs and the result to a scale of 6 before
            multiplying. Fraction digits past the sixth are lost, so small factors can collapse to zero,
            with no error.
            """,
        HowToFixIt: """
            Multiply in FLOAT with CAST, or in a wider scale the engine keeps, then round once at the end.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Compounding small rates",
                NoncompliantSql: """
                    CREATE TABLE dbo.Rates (Factor DECIMAL(12,8) NOT NULL);
                    GO
                    SELECT PRODUCT(Factor) FROM dbo.Rates;
                    """,
                NoncompliantExplanation: "Digits past the sixth decimal place are dropped before multiplying.",
                CompliantSql: """
                    CREATE TABLE dbo.Rates (Factor DECIMAL(12,8) NOT NULL);
                    GO
                    SELECT PRODUCT(CAST(Factor AS FLOAT)) FROM dbo.Rates;
                    """,
                CompliantExplanation: "Every input digit takes part."),
        ]);
}
