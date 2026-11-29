using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.WriteLoss;

internal static class MoneyDivision
{
    public static string RuleId => SarifRuleCatalog.WriteLossMoneyDivisionRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            Dividing money by money or by an integer produces money, which keeps four decimal places. The
            rest is dropped immediately, so multiplying the quotient again does not give the original
            value: 1 divided by 3 and multiplied by 3 is 0.9999.
            """,
        HowToFixIt: """
            Convert to DECIMAL before dividing and round at the end.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A share computed in money",
                NoncompliantSql: """
                    CREATE PROCEDURE dbo.Show (@total MONEY, @parts INT)
                    AS
                    BEGIN
                        SELECT @total / @parts * @parts;
                    END;
                    """,
                NoncompliantExplanation: "The quotient loses everything past the fourth decimal.",
                CompliantSql: """
                    CREATE PROCEDURE dbo.Show (@total MONEY, @parts INT)
                    AS
                    BEGIN
                        SELECT CONVERT(DECIMAL(19, 10), @total) / @parts * @parts;
                    END;
                    """,
                CompliantExplanation: "The division keeps more decimals."),
        ]);
}
