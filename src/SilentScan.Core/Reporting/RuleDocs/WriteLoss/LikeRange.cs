using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.WriteLoss;

internal static class LikeRange
{
    public static string RuleId => SarifRuleCatalog.WriteLossLikeRangeRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            A character range in a LIKE or PATINDEX pattern is evaluated in the sort order of the collation, not by
            character code. Under a linguistic collation, [0-9] also matches superscript digits, fractions
            and, in Unicode values, digits from other scripts, and under a case-sensitive collation [a-z]
            also matches most capital letters. A check written to allow only plain digits or lower-case
            letters therefore lets other characters through, and a later numeric conversion of such a value
            can fail or give NULL. A pattern that cannot match anything, such as one ending in an opening
            bracket, is not reported.
            """,
        HowToFixIt: """
            Compare under a binary collation, where a range means a range of character codes.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A digits-only check",
                NoncompliantSql: """
                    CREATE PROCEDURE dbo.ValidateCode (@code NVARCHAR(20))
                    AS
                    BEGIN
                        IF @code NOT LIKE '%[^0-9]%'
                            SELECT 'digits only';
                    END;
                    """,
                NoncompliantExplanation: "A value containing a superscript two passes the check.",
                CompliantSql: """
                    CREATE PROCEDURE dbo.ValidateCode (@code NVARCHAR(20))
                    AS
                    BEGIN
                        IF @code COLLATE Latin1_General_BIN2 NOT LIKE '%[^0-9]%'
                            SELECT 'digits only';
                    END;
                    """,
                CompliantExplanation: "Only the ten ASCII digits fall inside the range."),
        ]);
}
