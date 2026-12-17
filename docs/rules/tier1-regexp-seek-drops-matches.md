---
title: "REGEXP Seek Drops Matches - SilentScan rules"
description: "A REGEXP_LIKE predicate on an indexed column has an anchored literal prefix, but the flags or the part of the pattern after the range ends allow matches the seek range does not hold - when the engine seeks through that range, matching rows are silently left out."
---

[SilentScan](../index.md) / [All rules](../rules.md) / [Sargability &amp; index shape](../rules.md#sargability)

# REGEXP Seek Drops Matches

`silentscan/tier1/regexp-seek-drops-matches`

A medium-confidence or low-confidence finding of this same rule links here too - only the finding's certainty differs, not the underlying issue.

## Why is this an issue?

A REGEXP\_LIKE predicate on an indexed column has an anchored literal prefix, but the flags or the part of the pattern after the range ends allow matches the seek range does not hold - when the engine seeks through that range, matching rows are silently left out. Fires when the flags hold m, and the range covers only a match at the start of the value, not one at the start of a later line; the flags end with i, the column has a binary collation and the range holds a letter, which it keeps in the case the pattern wrote; the range stops at a quantifier, a later top-level alternative can match a value that does not start with the range prefix, and the column is a string column whose collation is one of the Latin1\_General or SQL\_Latin1\_General ones the range was checked on, long enough to hold that alternative, and not padded in a way that stops it matching; the range stops at a class of several plain characters, and a later top-level alternative can match a value outside the characters the class spans; the range stops at a class of several plain characters that the quantifier makes optional, so a value that skips the class matches without starting inside the range; a single-character class repeated at least twice follows a literal run, which the range builds from the repeated literal instead of the class character, and the pattern is not anchored at its end. Never fires when the column collation is not binary, so the range already covers both cases; the flags end with c, so the pattern asks for exactly the case the range holds; the range holds no letter, so ignoring case adds no value outside it; the flags hold neither m nor an effective i; the pattern has no quantifier, class repetition or alternative that lets a match start outside the range; every other alternative starts with the range prefix; the literal after an optional class starts a value inside the range; the repeated single-character class holds the same character as the literal before it, so the range is exact; the pattern ends with an anchor, so no longer value can match, and the one value that does can fall inside the range. Applies only at database compatibility level 170 or higher.

For a REGEXP\_LIKE pattern that starts with an anchored literal, the engine derives an index range from that literal and can seek it, evaluating the pattern only on the rows the range returns. The range does not take the flags into account.

With the `m` flag the anchor also matches at the start of every later line, but the range only holds values that begin with the literal. With the `i` flag on a binary collation the range keeps the case written in the pattern, so values in another case fall outside it. In both situations the query returns fewer rows through the seek than the same predicate returns through a scan, without an error. Which of the two happens depends on the plan, so the result can change when the data or statistics change.

The range is also built only from the pattern up to its first quantifier or class, and the rest of the pattern is not looked at. A top-level alternative after that point, a class that the quantifier makes optional (`^[ab]?c`), or a single-character class repeated at least twice (`^a[b]{2}`, whose range is built from the repeated literal instead of the class character, or `^[b]{2}`) lets a value match without lying inside the range, so the seek leaves it out. The finding detail names which of these applies: `alternation`, `optional-class` or `counted-class`.

A finding needs a value the column could hold that matches the pattern and lies outside the range, whether or not such a row exists today. The rule stays silent when it cannot decide that: for collations other than the plain `Latin1_General` and `SQL_Latin1_General` ones it was checked against, for fixed-length `CHAR` and `NCHAR` columns when the value would need to end exactly where the pattern ends (stored values are padded with spaces), when the value would not fit the column, when the table is hinted to scan (`FORCESCAN`, `INDEX`), when another condition or a check constraint on the same column can rule out the value, under `OR`, and under `NOT`.

## How can I fix it?

Remove the flag when the pattern does not need it. Otherwise force a scan with the `FORCESCAN` table hint, or make the predicate one the index cannot seek by wrapping the column in an expression such as `CONCAT(column, '')`. Both return what a scan returns, because every row reaches the pattern.

### Ignoring case on a binary collation loses rows through the index

**Noncompliant code example**

```sql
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
```

A seek reads only values that start with lower-case sku1, so a row holding SKU1 is never tested.

**Compliant solution**

```sql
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
```

The index cannot be sought through the expression, so every row is tested against the pattern with the flag applied.

### An alternative after a quantifier loses rows through the index

**Noncompliant code example**

```sql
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
```

The range is built from the text before the quantifier, so a value such as cd, which matches the second alternative, lies outside it and a seek never tests it.

**Compliant solution**

```sql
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
```

The index cannot be sought through the expression, so every row is tested against both alternatives.

## Verified by an automated test

This exact pattern also has a real, checked-in regression fixture in this tool's own test suite:

`tests/SilentScan.Tests/fixtures/tier1/REGEXP_SEEK_DROPS_MATCHES_fires.sql`

```sql
ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 170;
GO
CREATE TABLE dbo.Users (UserId INT NOT NULL PRIMARY KEY, DisplayName VARCHAR(40) COLLATE Latin1_General_100_BIN2 NOT NULL);
GO
CREATE INDEX IX_Users_DisplayName ON dbo.Users(DisplayName);
GO
SELECT UserId FROM dbo.Users WHERE REGEXP_LIKE(DisplayName, '^john', 'i');
```

---

Generated by `silentscan rules-doc` from RuleCatalog/RuleDocs - do not hand-edit.
