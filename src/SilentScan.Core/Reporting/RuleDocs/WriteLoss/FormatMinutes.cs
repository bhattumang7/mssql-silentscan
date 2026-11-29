using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.WriteLoss;

internal static class FormatMinutes
{
    public static string RuleId => SarifRuleCatalog.WriteLossFormatMinutesRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            FORMAT takes .NET format patterns, which are case-sensitive: MM is the month and mm is the
            minute. A pattern such as yyyy-mm-dd raises no error. It prints the minutes between the year and
            the day, which is 00 for every DATE value.
            """,
        HowToFixIt: """
            Write MM for the month.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A date formatted with mm",
                NoncompliantSql: """
                    CREATE PROCEDURE dbo.Show (@day DATE)
                    AS
                    BEGIN
                        SELECT FORMAT(@day, 'yyyy-mm-dd');
                    END;
                    """,
                NoncompliantExplanation: "15 March 2024 is printed as 2024-00-15.",
                CompliantSql: """
                    CREATE PROCEDURE dbo.Show (@day DATE)
                    AS
                    BEGIN
                        SELECT FORMAT(@day, 'yyyy-MM-dd');
                    END;
                    """,
                CompliantExplanation: "The month is printed."),
        ]);
}
