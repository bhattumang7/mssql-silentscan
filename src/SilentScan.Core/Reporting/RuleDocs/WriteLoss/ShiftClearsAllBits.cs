using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.WriteLoss;

internal static class ShiftClearsAllBits
{
    public static string RuleId => SarifRuleCatalog.WriteLossShiftClearsAllBitsRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            `LEFT_SHIFT`, `RIGHT_SHIFT`, `<<` and `>>` keep the type of the value being shifted. When the
            count is at least the width of that type every bit leaves it, and the result is zero with no
            error. Shifting a `TINYINT` by 8 to combine two bytes always gives 0.
            """,
        HowToFixIt: """
            Convert the value to a wider type before shifting it.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Two bytes combined into one number",
                NoncompliantSql: """
                    CREATE PROCEDURE dbo.Show (@high TINYINT, @low TINYINT)
                    AS
                    BEGIN
                        SELECT (@high << 8) | @low;
                    END;
                    """,
                NoncompliantExplanation: "The shift happens in TINYINT, so the high byte is lost.",
                CompliantSql: """
                    CREATE PROCEDURE dbo.Show (@high TINYINT, @low TINYINT)
                    AS
                    BEGIN
                        SELECT (CAST(@high AS INT) << 8) | @low;
                    END;
                    """,
                CompliantExplanation: "The shift happens in INT, which holds both bytes."),
        ]);
}
