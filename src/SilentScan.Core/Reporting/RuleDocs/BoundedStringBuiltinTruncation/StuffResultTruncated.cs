using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.BoundedStringBuiltinTruncation;

internal static class StuffResultTruncated
{
    public static string RuleId => SarifRuleCatalog.BoundedStringBuiltinTruncationRuleId(BoundedStringBuiltinTruncationFindingKind.StuffResultTruncated);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            When STUFF's input and replacement arguments are both non-MAX string literals, SQL Server
            caps the return type at VARCHAR(8000) or NVARCHAR(4000). Replacing a shorter slice with a
            longer replacement that pushes the combined result past that cap comes back silently
            truncated to the cap, with no error.

            The 8000 limit counts bytes, so in a database with a UTF-8 collation a literal made of
            multi-byte characters reaches it with fewer characters.
            """,
        HowToFixIt: """
            Cast the input literal to VARCHAR(MAX)/NVARCHAR(MAX) before calling STUFF
            (STUFF(CAST(@input AS VARCHAR(MAX)), @start, @length, @replacement)) if the full result is
            genuinely needed.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "STUFF growing a non-MAX literal past the 8000-byte cap",
                NoncompliantSql: "SELECT STUFF(REPLICATE('a', 7995), 1, 1, 'bbbbbbbbbbbbbbbbbbbb');",
                NoncompliantExplanation: "With a non-MAX literal input and replacement, replacing 1 byte with 20 bytes produces 8014 bytes, which is silently truncated to 8000 bytes.",
                CompliantSql: "SELECT STUFF(CAST('...' AS VARCHAR(MAX)), 1, 1, 'bbbbbbbbbbbbbbbbbbbb');",
                CompliantExplanation: "A VARCHAR(MAX) input is never capped - the full 8014-byte result comes back intact."),
        ]);
}
