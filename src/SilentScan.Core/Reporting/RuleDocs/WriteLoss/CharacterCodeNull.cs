using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.WriteLoss;

internal static class CharacterCodeNull
{
    public static string RuleId => SarifRuleCatalog.WriteLossCharacterCodeNullRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            `CHAR` and `NCHAR` return NULL for a code they have no character for. This includes codes
            above 65535 in a database whose collation has no supplementary characters, and codes above
            127 for `CHAR` under a UTF-8 collation. Concatenating the result with `+` makes the whole
            string NULL.
            """,
        HowToFixIt: """
            Use a code the function and the database collation support.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A character outside the basic plane",
                NoncompliantSql: """
                    CREATE PROCEDURE dbo.Show (@name NVARCHAR(50))
                    AS
                    BEGIN
                        SELECT @name + NCHAR(128512);
                    END;
                    """,
                NoncompliantExplanation: "Without supplementary character support NCHAR returns NULL, so the whole result is NULL.",
                CompliantSql: """
                    CREATE PROCEDURE dbo.Show (@name NVARCHAR(50))
                    AS
                    BEGIN
                        SELECT @name + NCHAR(55357) + NCHAR(56832);
                    END;
                    """,
                CompliantExplanation: "The two surrogate halves are valid codes in every collation."),
        ]);
}
