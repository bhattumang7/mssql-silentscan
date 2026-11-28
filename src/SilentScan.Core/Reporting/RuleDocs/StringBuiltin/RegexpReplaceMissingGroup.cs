using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.StringBuiltin;

internal static class RegexpReplaceMissingGroup
{
    public static string RuleId => SarifRuleCatalog.RegexpReplaceMissingGroupRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            A backslash-digit token in a REGEXP_REPLACE replacement string substitutes the text
            of the capturing group with that number. When the pattern has no such group, the engine
            raises no error: the token is replaced with nothing. A pattern that lost a pair of
            parentheses during an edit, or one that uses (?:...) where a capture was intended,
            therefore keeps running and quietly deletes the text the replacement meant to keep.

            Only fires when both the pattern and the replacement are string literals. Groups opened
            with (?...) do not capture unless they are named with (?P<name>...), and parentheses
            inside a character class or a \Q...\E literal run do not count. Only one digit follows
            the backslash, and a doubled backslash is a literal backslash.
            """,
        HowToFixIt: """
            Add the capturing group the replacement refers to, or correct the group number. Double
            the backslash if the output is meant to contain a literal backslash followed by a digit.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "A replacement referring to a group the pattern does not capture",
                NoncompliantSql: """
                    SELECT REGEXP_REPLACE('abc123', '(?:[a-z]+)([0-9]+)', '\2') AS Digits;
                    """,
                NoncompliantExplanation: "(?:...) does not capture, so the pattern has one group and \\2 is replaced with nothing: the result is an empty string.",
                CompliantSql: """
                    SELECT REGEXP_REPLACE('abc123', '(?:[a-z]+)([0-9]+)', '\1') AS Digits;
                    """,
                CompliantExplanation: "\\1 names the only capturing group, so the result is '123'.",
                RequiresLatestEngine: true),
        ]);
}
