using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.WriteLoss;

internal static class TextConversion
{
    public static string RuleId => SarifRuleCatalog.WriteLossTextConversionRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            When a FLOAT, REAL, MONEY, SMALLMONEY or DATETIME value is assigned to a string without an
            explicit CONVERT, SQL Server uses its default text form and raises no error. That form keeps at
            most six significant digits of an approximate number, so 1234567.891 becomes 1.23457e+006. It
            keeps two decimal places of a money value, so 10.1299 becomes 10.13. It keeps no seconds of a
            DATETIME.

            CONCAT and CONCAT_WS convert their arguments in the same way, so a number or DATETIME
            passed to them loses the same digits or seconds.
            """,
        HowToFixIt: """
            Use CONVERT with a style that keeps the whole value: style 3 for FLOAT and REAL, style 2 for
            MONEY and SMALLMONEY, and style 121 for DATETIME.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A money value assigned to a string",
                NoncompliantSql: """
                    CREATE TABLE dbo.Audit (Note VARCHAR(50) NOT NULL);

                    GO
                    CREATE PROCEDURE dbo.LogRate (@rate MONEY)
                    AS
                    BEGIN
                        INSERT INTO dbo.Audit (Note) VALUES (@rate);
                    END;
                    """,
                NoncompliantExplanation: "The default conversion keeps two decimal places, so the third and fourth are silently rounded away.",
                CompliantSql: """
                    CREATE TABLE dbo.Audit (Note VARCHAR(50) NOT NULL);

                    GO
                    CREATE PROCEDURE dbo.LogRate (@rate MONEY)
                    AS
                    BEGIN
                        INSERT INTO dbo.Audit (Note) VALUES (CONVERT(VARCHAR(50), @rate, 2));
                    END;
                    """,
                CompliantExplanation: "Style 2 writes all four decimal places."),
        ]);
}
