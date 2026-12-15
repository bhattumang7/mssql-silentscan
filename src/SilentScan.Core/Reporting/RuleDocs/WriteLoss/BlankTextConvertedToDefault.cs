using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.WriteLoss;

internal static class BlankTextConvertedToDefault
{
    public static string RuleId => SarifRuleCatalog.WriteLossBlankTextRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            An empty string or a string of spaces is not an error when SQL Server converts it to a number
            or a date. Integers, BIT, REAL, FLOAT, MONEY and SMALLMONEY take the value 0, and date and
            time types take 1900-01-01 (or 00:00:00 for TIME). A column that was meant to hold "no value"
            ends up holding a real value that reports, comparisons and aggregates treat as data.
            """,
        HowToFixIt: """
            Use NULL for a missing value. If the empty string comes from input, convert it with
            NULLIF(value, '') before it reaches the typed target.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "An empty string written to a date column",
                NoncompliantSql: """
                    CREATE TABLE dbo.Shipment (Id INT NOT NULL, ShippedOn DATE NULL);

                    GO
                    CREATE PROCEDURE dbo.Reset (@id INT)
                    AS
                    BEGIN
                        UPDATE dbo.Shipment SET ShippedOn = '' WHERE Id = @id;
                    END;
                    """,
                NoncompliantExplanation: "The empty string is converted to 1900-01-01, so the shipment looks as if it left in 1900.",
                CompliantSql: """
                    CREATE TABLE dbo.Shipment (Id INT NOT NULL, ShippedOn DATE NULL);

                    GO
                    CREATE PROCEDURE dbo.Reset (@id INT)
                    AS
                    BEGIN
                        UPDATE dbo.Shipment SET ShippedOn = NULL WHERE Id = @id;
                    END;
                    """,
                CompliantExplanation: "NULL states that there is no date."),
        ]);
}
