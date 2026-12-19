using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.ControlFlow;

internal static class UnsizedDecimalDropsFraction
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.UnsizedDecimalDropsFraction);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            `DECIMAL` or `NUMERIC` written without precision and scale means `DECIMAL(18,0)`. Converting a
            value with a fraction to it rounds the fraction away, with no error or warning.
            """,
        HowToFixIt: """
            Write the precision and scale: `CAST(Amount AS DECIMAL(19,4))`.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Unsized DECIMAL",
                NoncompliantSql: """
                    CREATE TABLE dbo.Prices (Amount DECIMAL(10,2) NOT NULL);
                    SELECT CAST(Amount AS DECIMAL) FROM dbo.Prices;
                    """,
                NoncompliantExplanation: "12.50 comes back as 13.",
                CompliantSql: """
                    SELECT CAST(Amount AS DECIMAL(10,2)) FROM dbo.Prices;
                    """,
                CompliantExplanation: "The fraction is kept."),
        ]);
}
