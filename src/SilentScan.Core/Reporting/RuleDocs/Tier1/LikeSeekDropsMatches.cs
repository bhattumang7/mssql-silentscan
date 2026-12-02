using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.Tier1;

internal static class LikeSeekDropsMatches
{
    public static string RuleId => SarifRuleCatalog.Tier1RuleId(SargabilityFindingKind.LikeSeekDropsMatches);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            In a LIKE pattern, the set `[^]` with nothing after the caret before the closing bracket
            matches any one character, like `_` does. When the column has an index the engine can
            seek it, and for a pattern that holds `[^]` the index range it builds is the literal
            text up to and including the caret, so `Name LIKE 'a[^]'` reads only the value `a^`
            while a scan returns every two-character value that starts with `a`. The query returns
            fewer rows through the seek than the same predicate returns through a scan, without an
            error (checked on SQL Server 2022 and 2025, on every collation tried: a case-insensitive
            Windows one, a SQL one, a binary one, a Unicode column and a UTF-8 one). Which of the two
            plans runs depends on the data and statistics, so the result can change when they do.

            Only a literal pattern with no `ESCAPE` clause, no later `]` and not starting with
            `[^]%` is reported. `[^]]` and `[^]a]` are negated sets that hold the closing bracket and
            are not affected, and neither is a pattern without a seekable
            index on the column, a negated `NOT LIKE`, or a table hinted to scan. The rule stays
            silent when another condition or a check constraint on the same column can rule out the
            value, under `OR`, and under `NOT`.
            """,
        HowToFixIt: """
            Write the pattern with `_` where any single character is meant (`LIKE 'a_'`), which both
            plans evaluate the same way. Otherwise force a scan with the `FORCESCAN` table hint.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "An empty negated set loses rows through the index",
                NoncompliantSql: """
                    CREATE TABLE dbo.Products
                    (
                        ProductId INT         NOT NULL PRIMARY KEY,
                        Sku       VARCHAR(20) COLLATE Latin1_General_CI_AS NOT NULL
                    );
                    CREATE INDEX IX_Products_Sku ON dbo.Products(Sku);

                    SELECT ProductId
                    FROM dbo.Products
                    WHERE Sku LIKE 'a[^]';
                    """,
                NoncompliantExplanation: "The seek reads only the value a^, so a row holding ab or ax is never tested, while a scan returns it.",
                CompliantSql: """
                    CREATE TABLE dbo.Products
                    (
                        ProductId INT         NOT NULL PRIMARY KEY,
                        Sku       VARCHAR(20) COLLATE Latin1_General_CI_AS NOT NULL
                    );
                    CREATE INDEX IX_Products_Sku ON dbo.Products(Sku);

                    SELECT ProductId
                    FROM dbo.Products
                    WHERE Sku LIKE 'a_';
                    """,
                CompliantExplanation: "The underscore matches any one character on every plan, so the seek and the scan return the same rows."),
        ]);
}
