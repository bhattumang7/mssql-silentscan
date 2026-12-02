using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.CallGraph;

internal static class ScalarFunctionArgumentTypeMismatch
{
    public static string RuleId => SarifRuleCatalog.ScalarFunctionArgumentMismatchRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            A call of a scalar user-defined function, such as `SELECT dbo.fn_Code(Name) FROM dbo.T`,
            converts every argument to the function's declared parameter type before the function
            body runs. The conversion is an assignment: no error is raised when it cuts or rounds
            the value.

            Checked on SQL Server 2022 and 2025: a `VARCHAR(10)` column, variable or literal passed
            to a `VARCHAR(3)` parameter arrives cut to three characters, and a `DECIMAL(10,4)` value
            passed to `DECIMAL(5,2)` arrives rounded. A `DATETIME` passed to a `VARCHAR` parameter
            arrives as `Jan  2 2020  3:04AM` (seconds and milliseconds gone), a `MONEY` value as
            `1234.57` (the last two decimals gone), and an `NVARCHAR` value loses every character
            outside the target collation's code page.

            A conversion the engine rejects is not reported: an integer too large for a `TINYINT`
            parameter raises error 220, and a rounded decimal raises error 8115 under
            `SET NUMERIC_ROUNDABORT ON`.
            """,
        HowToFixIt: """
            Declare the function's parameter at least as wide as the values callers pass, or convert
            the argument explicitly at the call site so the narrowing is visible and deliberate.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A wider column passed to a narrower scalar function parameter",
                NoncompliantSql: """
                    CREATE TABLE dbo.Customers (CustomerId INT NOT NULL PRIMARY KEY, Name VARCHAR(10) NOT NULL);
                    GO
                    CREATE FUNCTION dbo.fn_Prefix (@Name VARCHAR(3))
                    RETURNS VARCHAR(3)
                    AS
                    BEGIN
                        RETURN @Name;
                    END;
                    GO
                    CREATE PROCEDURE dbo.GetPrefixes
                    AS
                    BEGIN
                        SELECT dbo.fn_Prefix(Name) FROM dbo.Customers;
                    END;
                    """,
                NoncompliantExplanation: "Name is VARCHAR(10) but the function's parameter is VARCHAR(3): every name longer than three characters arrives cut, with no error.",
                CompliantSql: """
                    CREATE FUNCTION dbo.fn_Prefix (@Name VARCHAR(10))
                    RETURNS VARCHAR(3)
                    AS
                    BEGIN
                        RETURN LEFT(@Name, 3);
                    END;
                    """,
                CompliantExplanation: "The parameter is as wide as the column, so the whole value reaches the function and the shortening is an explicit LEFT."),
        ]);
}
