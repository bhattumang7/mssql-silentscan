using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.Predicates;

internal static class DateTimeEquality
{
    public static string RuleId => SarifRuleCatalog.DateTimeEqualityRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            `DATETIME` stores time in steps of one three-hundredth of a second. From compatibility
            level 130, comparing it with `DATETIME2` or `DATETIMEOFFSET` converts the stored value
            exactly, so a value shown as `.013` becomes `.0133333`. A `DATETIME2` value holding
            `.013` is not equal to it, and the row is left out with no error. Neither is a
            `DATETIME2(7)` copy of the same value, which holds only seven of the repeating digits.
            """,
        HowToFixIt: """
            Convert the finer operand to DATETIME, or give both sides the same type.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A DATETIME column searched with a DATETIME2 parameter",
                NoncompliantSql: """
                    CREATE TABLE dbo.Events (Id INT NOT NULL, At DATETIME NOT NULL);
                    GO
                    CREATE PROCEDURE dbo.Show (@at DATETIME2(3))
                    AS
                    BEGIN
                        SELECT Id FROM dbo.Events WHERE At = @at;
                    END;
                    """,
                NoncompliantExplanation: "A row stored at .013 is not returned when the parameter holds .013.",
                CompliantSql: """
                    CREATE TABLE dbo.Events (Id INT NOT NULL, At DATETIME NOT NULL);
                    GO
                    CREATE PROCEDURE dbo.Show (@at DATETIME2(3))
                    AS
                    BEGIN
                        SELECT Id FROM dbo.Events WHERE At = CAST(@at AS DATETIME);
                    END;
                    """,
                CompliantExplanation: "Both sides are DATETIME, so the same rounding applies to each."),
        ]);
}
