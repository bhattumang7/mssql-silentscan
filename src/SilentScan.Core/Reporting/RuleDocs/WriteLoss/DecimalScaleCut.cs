using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.WriteLoss;

internal static class DecimalScaleCut
{
    public static string RuleId => SarifRuleCatalog.WriteLossDecimalScaleRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            A decimal result is limited to 38 digits. When the rules for multiplication, division, addition
            or subtraction ask for more (adding a DECIMAL(38, 10) to a DECIMAL(38, 2) needs 47), SQL Server
            keeps the integer digits and reduces the scale, often to 6. The remaining decimal places are
            rounded away.
            """,
        HowToFixIt: """
            Declare operands only as wide as their values need.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A rate multiplied in the widest decimal type",
                NoncompliantSql: """
                    CREATE PROCEDURE dbo.ApplyRate (@amount DECIMAL(38, 10), @rate DECIMAL(38, 10))
                    AS
                    BEGIN
                        SELECT @amount * @rate;
                    END;
                    """,
                NoncompliantExplanation: "The product keeps six decimal places.",
                CompliantSql: """
                    CREATE PROCEDURE dbo.ApplyRate (@amount DECIMAL(18, 8), @rate DECIMAL(18, 8))
                    AS
                    BEGIN
                        SELECT @amount * @rate;
                    END;
                    """,
                CompliantExplanation: "The product keeps every decimal place."),
        ]);
}
