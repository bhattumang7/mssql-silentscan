using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.WriteLoss;

internal static class TryConversionRoundAbort
{
    public static string RuleId => SarifRuleCatalog.WriteLossTryConversionRoundAbortRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            With NUMERIC_ROUNDABORT ON a conversion that has to reduce the number of decimal places is
            an error, and TRY_CAST and TRY_CONVERT turn that error into NULL. For a DECIMAL, NUMERIC,
            MONEY or SMALLMONEY source converted to DECIMAL or NUMERIC with fewer decimal places the
            declared types alone decide it: every value comes back NULL, including 0 and 1.50, with no
            error and no warning.

            The rule reports a column or variable only where the module has certainly set
            NUMERIC_ROUNDABORT ON before the statement. A setting inherited from the caller or made on
            one branch only is not reported.
            """,
        HowToFixIt: """
            Set NUMERIC_ROUNDABORT OFF, which is the default, so that the conversion rounds. Where the
            setting has to stay on, keep at least as many decimal places as the source type has.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "An amount converted to two decimal places",
                NoncompliantSql: """
                    CREATE TABLE dbo.Payment (Amount MONEY NOT NULL);

                    GO
                    CREATE PROCEDURE dbo.ListPayments
                    AS
                    BEGIN
                        SET NUMERIC_ROUNDABORT ON;
                        SELECT TRY_CAST(Amount AS DECIMAL(19, 2)) FROM dbo.Payment;
                    END;
                    """,
                NoncompliantExplanation: "MONEY has four decimal places, so every row comes back as NULL.",
                CompliantSql: """
                    CREATE TABLE dbo.Payment (Amount MONEY NOT NULL);

                    GO
                    CREATE PROCEDURE dbo.ListPayments
                    AS
                    BEGIN
                        SELECT TRY_CAST(Amount AS DECIMAL(19, 2)) FROM dbo.Payment;
                    END;
                    """,
                CompliantExplanation: "With the setting off the conversion rounds to two decimal places."),
        ]);
}
