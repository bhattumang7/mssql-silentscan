using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.WriteLoss;

internal static class DateAddFraction
{
    public static string RuleId => SarifRuleCatalog.WriteLossDateAddFractionRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            DATEADD takes a whole number. A fraction is removed without any error, so adding one and a half
            days adds one day. A money amount is rounded to a whole number instead of cut.
            """,
        HowToFixIt: """
            Convert the amount to a smaller date part.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A duration in fractional days",
                NoncompliantSql: """
                    CREATE PROCEDURE dbo.Due (@start DATETIME, @days DECIMAL(9, 2))
                    AS
                    BEGIN
                        SELECT DATEADD(day, @days, @start);
                    END;
                    """,
                NoncompliantExplanation: "One and a half days adds one day.",
                CompliantSql: """
                    CREATE PROCEDURE dbo.Due (@start DATETIME, @days DECIMAL(9, 2))
                    AS
                    BEGIN
                        SELECT DATEADD(hour, CONVERT(INT, @days * 24), @start);
                    END;
                    """,
                CompliantExplanation: "The half day is added as hours."),
        ]);
}
