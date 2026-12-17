using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.StringBuiltin;

internal static class UnistrOutOfRangeCodePoint
{
    public static string RuleId => SarifRuleCatalog.ControlFlowRiskRuleId(ControlFlowRiskFindingKind.UnistrOutOfRangeCodePoint);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            Unicode code points range from `U+0000` to `U+10FFFF`. When `UNISTR` decodes a
            6-digit escape sequence `\+XXXXXX` above `10FFFF` (for example `\+110000`), SQL Server
            does not reject the out-of-range value and instead wraps the UTF-16 surrogate arithmetic,
            silently producing corrupted characters.
            """,
        HowToFixIt: """
            Use valid Unicode code points in `U+0000`..`U+10FFFF`, or escape a literal backslash and
            hex digits as two characters if they were not meant as a code point.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "6-digit escape above U+10FFFF in UNISTR",
                NoncompliantSql: """
                    SELECT UNISTR(N'\+110000');
                    """,
                NoncompliantExplanation: "110000 exceeds U+10FFFF and silently wraps into corrupted UTF-16 code units.",
                CompliantSql: """
                    SELECT UNISTR(N'\+10FFFF');
                    """,
                CompliantExplanation: "10FFFF is within the Unicode scalar range U+0000..U+10FFFF."),
        ]);
}
