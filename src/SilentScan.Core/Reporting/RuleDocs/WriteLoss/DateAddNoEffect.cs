using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.WriteLoss;

internal static class DateAddNoEffect
{
    public static string RuleId => SarifRuleCatalog.WriteLossDateAddNoEffectRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            datetime counts in steps of about three milliseconds, smalldatetime in minutes, and datetime2,
            time and datetimeoffset in the steps their scale allows. An amount smaller than half a step is
            rounded away, and the value comes back unchanged.
            """,
        HowToFixIt: """
            Use a type with enough precision for the amount being added.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "One millisecond added to a datetime",
                NoncompliantSql: """
                    CREATE PROCEDURE dbo.Advance (@at DATETIME)
                    AS
                    BEGIN
                        SELECT DATEADD(millisecond, 1, @at);
                    END;
                    """,
                NoncompliantExplanation: "The result equals the input.",
                CompliantSql: """
                    CREATE PROCEDURE dbo.Advance (@at DATETIME2(7))
                    AS
                    BEGIN
                        SELECT DATEADD(millisecond, 1, @at);
                    END;
                    """,
                CompliantExplanation: "datetime2 holds the millisecond."),
        ]);
}
