using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class AggregateDecimalScaleCut
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.AggregateDecimalScaleCut);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            `SUM` of a decimal column returns precision 38 whatever the column's precision. Adding two
            such sums of different scales needs more than 38 digits, so SQL Server keeps the integer
            digits and cuts the scale to the smaller one: `SUM(Price) + SUM(Tax)` over `DECIMAL(18, 2)`
            and `DECIMAL(18, 4)` columns is a `DECIMAL(38, 2)`, and the extra two decimals of the tax
            are rounded away.
            """,
        HowToFixIt: """
            Cast the sums to one type that holds both before adding them:
            `CAST(SUM(Price) AS DECIMAL(24, 4)) + CAST(SUM(Tax) AS DECIMAL(24, 4))`.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Total of two aggregates with different scales",
                NoncompliantSql: """
                    CREATE TABLE dbo.Lines (Price DECIMAL(10, 2) NOT NULL, Tax DECIMAL(10, 4) NOT NULL);
                    SELECT SUM(Price) + SUM(Tax) FROM dbo.Lines;
                    """,
                NoncompliantExplanation: "The result keeps the scale of Price, so the Tax decimals beyond two places are lost.",
                CompliantSql: """
                    SELECT CAST(SUM(Price) AS DECIMAL(24, 4)) + CAST(SUM(Tax) AS DECIMAL(24, 4)) FROM dbo.Lines;
                    """,
                CompliantExplanation: "Both sums are cast to the larger scale first."),
        ]);
}
