using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.WriteLoss;

internal static class PowerResultTruncated
{
    public static string RuleId => SarifRuleCatalog.WriteLossPowerResultRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            `POWER` returns the type of its first argument for integer types. With an `INT` base, a
            negative or fractional exponent is computed and then cut back to a whole number with no
            error: `POWER(2, -1)` returns 0 and `POWER(2, 0.5)` returns 1. A `DECIMAL` base keeps its
            own scale in the same way: `POWER(10.0, -2)` returns .0.
            """,
        HowToFixIt: """
            Convert the base to FLOAT or to a DECIMAL with enough scale before raising it.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A discount factor raised from an integer",
                NoncompliantSql: """
                    CREATE PROCEDURE dbo.Show (@periods INT)
                    AS
                    BEGIN
                        SELECT POWER(@periods, -1);
                    END;
                    """,
                NoncompliantExplanation: "The result type is INT, so the reciprocal of any value above 1 is returned as 0.",
                CompliantSql: """
                    CREATE PROCEDURE dbo.Show (@periods INT)
                    AS
                    BEGIN
                        SELECT POWER(CAST(@periods AS FLOAT), -1);
                    END;
                    """,
                CompliantExplanation: "A FLOAT base gives a FLOAT result, which keeps the fraction."),
        ]);
}
