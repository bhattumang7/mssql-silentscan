using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.Correctness;

internal static class WeightlessLiteral
{
    public static string RuleId => SarifRuleCatalog.WeightlessLiteralRuleId;

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            A collation weighs each character when it compares strings, and a character with no
            weight is skipped as if it were not there. Under a version 80 collation (the default
            Latin1_General_CI_AS, every SQL_ collation, and any Windows collation name without a
            _90, _100, _140 or _160 version) that covers every supplementary character, which
            means every emoji, plus many other blocks such as CJK Extension A, Braille and several
            scripts. A literal made only of such characters therefore equals the empty string and
            equals every other literal made only of such characters. Oracle-confirmed (SQL Server
            2025): WHERE Name = N'😀' returns the rows holding '' and the rows holding any other
            emoji, WHERE Name <> N'😀' drops the empty rows, and IN, BETWEEN and LIKE behave the
            same way, with no error. A literal mixing such characters with ordinary ones, such as
            N'a😀', also equals the same value without them.

            Version 90 and later weigh supplementary characters (as separate surrogate units),
            so the same predicate is exact there, as it is under a BIN or BIN2 collation. Each
            version still skips a smaller set of characters.

            Fires for =, <>, IN, BETWEEN and LIKE when one side is a column whose collation (the
            column's own, or an explicit COLLATE on it) is not binary and the other side is an
            N'...' literal containing at least one character the collation version skips. High
            confidence when every character of the literal is skipped, medium when only some are.
            """,
        HowToFixIt: """
            Compare under a collation that weighs the character: add COLLATE Latin1_General_100_CI_AS
            (or any _100_ collation, or a _BIN2 collation) to the column side, or move the column
            to such a collation. A _SC collation is not needed for equality, only for length and
            substring functions.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Emoji literal against a version 80 column",
                NoncompliantSql: """
                    CREATE TABLE dbo.Customer (Id INT NOT NULL PRIMARY KEY, Nickname NVARCHAR(40) COLLATE Latin1_General_CI_AS NOT NULL);
                    GO
                    SELECT * FROM dbo.Customer WHERE Nickname = N'😀';
                    """,
                NoncompliantExplanation: "Nickname uses a version 80 collation, which gives supplementary characters no weight, so the predicate also returns every customer whose nickname is empty or another emoji.",
                CompliantSql: """
                    SELECT * FROM dbo.Customer WHERE Nickname COLLATE Latin1_General_100_CI_AS = N'😀';
                    """,
                CompliantExplanation: "A version 100 collation weighs each surrogate unit, so only the same emoji matches.",
                RequiresLatestEngine: false),
        ]);
}
