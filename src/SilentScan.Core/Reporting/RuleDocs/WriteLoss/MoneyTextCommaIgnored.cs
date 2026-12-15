using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.WriteLoss;

internal static class MoneyTextCommaIgnored
{
    public static string RuleId => SarifRuleCatalog.WriteLossMoneyTextCommaRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            Converting text to MONEY or SMALLMONEY skips every comma in the text, wherever it stands, and
            raises no error. '1,234.50' is read as 1234.50, which is what was meant, but '1,5' is read as
            15.0000 and '12,34,5' as 12345.0000. A decimal comma written by a European format therefore
            multiplies the amount by ten or more without any warning. DECIMAL does not behave this way: it
            rejects the same text.
            """,
        HowToFixIt: """
            Pass the amount with a point as the decimal separator and no thousands separators, or pass a
            numeric value instead of text.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A decimal comma written to a MONEY column",
                NoncompliantSql: """
                    CREATE TABLE dbo.Payment (Id INT NOT NULL, Amount MONEY NOT NULL);

                    GO
                    CREATE PROCEDURE dbo.Add
                    AS
                    BEGIN
                        INSERT INTO dbo.Payment (Id, Amount) VALUES (1, '12,5');
                    END;
                    """,
                NoncompliantExplanation: "The comma is dropped and the stored amount is 125.0000.",
                CompliantSql: """
                    CREATE TABLE dbo.Payment (Id INT NOT NULL, Amount MONEY NOT NULL);

                    GO
                    CREATE PROCEDURE dbo.Add
                    AS
                    BEGIN
                        INSERT INTO dbo.Payment (Id, Amount) VALUES (1, 12.5);
                    END;
                    """,
                CompliantExplanation: "The amount is a number, so no text is parsed."),
        ]);
}
