using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.Predicates;

internal static class SoundexAlgorithmChange
{
    public static string RuleId => SarifRuleCatalog.SoundexAlgorithmChangeRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            From compatibility level 110, SOUNDEX collapses adjacent same-digit consonants across uppercase H or W and ignores a second letter with the same digit as the first letter.
            """,
        HowToFixIt: """
            Do not depend on identical SOUNDEX codes across compatibility levels 100 and 110+, or store precomputed keys explicitly.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "SOUNDEX on a constant whose code changes at level 110",
                NoncompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 100;
                    GO
                    SELECT SOUNDEX('ASHCRAFT');
                    """,
                NoncompliantExplanation: "Returns A226 below level 110 and A261 from level 110.",
                CompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 110;
                    GO
                    SELECT SOUNDEX('ASHCRAFT');
                    """,
                CompliantExplanation: "Evaluated at level 110+ with consistent modern SOUNDEX rules."),
        ]);
}
