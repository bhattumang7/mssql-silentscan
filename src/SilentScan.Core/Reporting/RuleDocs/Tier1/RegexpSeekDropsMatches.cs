using SilentScan.Core.Predicates;
using SilentScan.Core.Reporting.Sarif;

namespace SilentScan.Core.Reporting.RuleDocs.Tier1;

internal static class RegexpSeekDropsMatches
{
    public static string RuleId => SarifRuleCatalog.Tier1RuleId(SargabilityFindingKind.RegexpSeekDropsMatches);

    public static RuleDocContent Content { get; } = new(
        WhyItMatters: """
            For a REGEXP_LIKE pattern that starts with an anchored literal, the engine derives an
            index range from that literal and can seek it, evaluating the pattern only on the rows
            the range returns. The range does not take the flags into account.

            With the `m` flag the anchor also matches at the start of every later line, but the
            range only holds values that begin with the literal. With the `i` flag on a binary
            collation the range keeps the case written in the pattern, so values in another case
            fall outside it. In both situations the query returns fewer rows through the seek than
            the same predicate returns through a scan, without an error. Which of the two happens
            depends on the plan, so the result can change when the data or statistics change.

            The range is also built only from the pattern up to its first quantifier or class, and
            the rest of the pattern is not looked at. A top-level alternative after that point, a
            class that the quantifier makes optional (`^[ab]?c`), or a single-character class
            repeated at least twice after a literal (`^a[b]{2}`, whose range is built from the
            repeated literal instead of the class character) lets a value match without lying
            inside the range, so the seek leaves it out. The finding detail names which of these
            applies: `alternation`, `optional-class` or `counted-class`.

            A finding needs a value the column could hold that matches the pattern and lies outside
            the range, whether or not such a row exists today. The rule stays silent when it cannot
            decide that: for collations other than the plain `Latin1_General` and
            `SQL_Latin1_General` ones it was checked against, for fixed-length `CHAR` and `NCHAR`
            columns when the value would need to end exactly where the pattern ends (stored values
            are padded with spaces), when the value would not fit the column, when the table is
            hinted to scan (`FORCESCAN`, `INDEX`), when another condition or a check constraint on
            the same column can rule out the value, under `OR`, and under `NOT`.
            """,
        HowToFixIt: """
            Remove the flag when the pattern does not need it. Otherwise force a scan with the
            `FORCESCAN` table hint, or make the predicate one the index cannot seek by wrapping the
            column in an expression such as `CONCAT(column, '')`. Both return what a scan returns,
            because every row reaches the pattern.
            """,
        Examples:
        [
            new RuleDocExample(
                Title: "Ignoring case on a binary collation loses rows through the index",
                NoncompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 170;
                    GO
                    CREATE TABLE dbo.Products
                    (
                        ProductId INT          NOT NULL PRIMARY KEY,
                        Sku       VARCHAR(50)  COLLATE Latin1_General_100_BIN2 NOT NULL
                    );
                    CREATE INDEX IX_Products_Sku ON dbo.Products(Sku);

                    SELECT ProductId
                    FROM dbo.Products
                    WHERE REGEXP_LIKE(Sku, '^sku1', 'i');
                    """,
                NoncompliantExplanation: "A seek reads only values that start with lower-case sku1, so a row holding SKU1 is never tested.",
                CompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 170;
                    GO
                    CREATE TABLE dbo.Products
                    (
                        ProductId INT          NOT NULL PRIMARY KEY,
                        Sku       VARCHAR(50)  COLLATE Latin1_General_100_BIN2 NOT NULL
                    );
                    CREATE INDEX IX_Products_Sku ON dbo.Products(Sku);

                    SELECT ProductId
                    FROM dbo.Products
                    WHERE REGEXP_LIKE(CONCAT(Sku, ''), '^sku1', 'i');
                    """,
                CompliantExplanation: "The index cannot be sought through the expression, so every row is tested against the pattern with the flag applied.",
                RequiresLatestEngine: true),
            new RuleDocExample(
                Title: "An alternative after a quantifier loses rows through the index",
                NoncompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 170;
                    GO
                    CREATE TABLE dbo.Products
                    (
                        ProductId INT          NOT NULL PRIMARY KEY,
                        Sku       VARCHAR(50)  COLLATE Latin1_General_100_CI_AS NOT NULL
                    );
                    CREATE INDEX IX_Products_Sku ON dbo.Products(Sku);

                    SELECT ProductId
                    FROM dbo.Products
                    WHERE REGEXP_LIKE(Sku, '^ab+|cd');
                    """,
                NoncompliantExplanation: "The range is built from the text before the quantifier, so a value such as cd, which matches the second alternative, lies outside it and a seek never tests it.",
                CompliantSql: """
                    ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 170;
                    GO
                    CREATE TABLE dbo.Products
                    (
                        ProductId INT          NOT NULL PRIMARY KEY,
                        Sku       VARCHAR(50)  COLLATE Latin1_General_100_CI_AS NOT NULL
                    );
                    CREATE INDEX IX_Products_Sku ON dbo.Products(Sku);

                    SELECT ProductId
                    FROM dbo.Products
                    WHERE REGEXP_LIKE(CONCAT(Sku, ''), '^ab+|cd');
                    """,
                CompliantExplanation: "The index cannot be sought through the expression, so every row is tested against both alternatives.",
                RequiresLatestEngine: true),
        ]);
}
