---
title: "CHARINDEX Or Left On Column - SilentScan rules"
description: "CHARINDEX(x, col) or LEFT(col, n) wraps a column inside a predicate - a prefix-match shape (CHARINDEX(x, col) = 1, or LEFT(col, n) = x with LEN(x) = n) can be rewritten as col LIKE 'x%' when x is non-empty, has no trailing spaces and has every %, _ and [ escaped; any other shape is a genuine substring search with no sargable rewrite."
---

[SilentScan](../index.md) / [All rules](../rules.md) / [Sargability &amp; index shape](../rules.md#sargability)

# CHARINDEX Or Left On Column

`silentscan/tier1/charindex-or-left-on-column`

A medium-confidence or low-confidence finding of this same rule links here too - only the finding's certainty differs, not the underlying issue.

## Why is this an issue?

CHARINDEX(x, col) or LEFT(col, n) wraps a column inside a predicate - a prefix-match shape (CHARINDEX(x, col) = 1, or LEFT(col, n) = x with LEN(x) = n) can be rewritten as col LIKE 'x%' when x is non-empty, has no trailing spaces and has every %, \_ and \[ escaped; any other shape is a genuine substring search with no sargable rewrite. Fires when wrapped column predicate. Never fires when residual beside a key seek.

CHARINDEX(x, col) and LEFT(col, n) are both function wraps around the column, so both defeat an index seek exactly like any other wrapped-column pattern - but this rule treats them specially because, unlike a genuine substring search, some uses of these two functions are actually asking a prefix question in disguise, and a prefix question has a sargable rewrite available.

CHARINDEX(x, col) = 1 asks "does col start with x" - CHARINDEX returns the 1-based position of the first match, and requiring that position to be exactly 1 means the match has to be at the very start of the string. That's precisely what col LIKE 'x%' asks too, with the difference that LIKE with a trailing (not leading) wildcard IS seekable, per the LeadingWildcardLike rule's own logic in reverse. Similarly, LEFT(col, n) = 'x' where LEN('x') = n is asking "do the first n characters of col equal x" - again exactly a prefix question, again rewritable as col LIKE 'x%'.

Any other use of CHARINDEX or LEFT against a column - CHARINDEX(x, col) &gt; 0 (does col contain x anywhere), CHARINDEX(x, col) = 5 (does the match start at position 5 specifically), LEFT(col, n) = 'x' where LEN('x') != n - is a genuine substring or fixed-position search with no equivalent LIKE rewrite, and needs full-text search or a computed/indexed column to become sargable, the same as any other genuine substring search.

## How can I fix it?

For the prefix-match shape specifically - CHARINDEX(x, col) = 1, or LEFT(col, n) = x where LEN(x) = n - rewrite as col LIKE 'x%', which can seek. The two forms match the same rows only when x is a non-empty value with no trailing spaces and every %, \_ and \[ in it is escaped (for example \[%\], \[\_\], \[\[\]). Without escaping, or with trailing spaces or an empty x, the LIKE form matches different rows. For any other shape (a genuine substring search, or a fixed non-1 starting position), there is no equivalent LIKE rewrite - the same full-text-search or computed-column approach LeadingWildcardLike's own fix guidance describes applies here too.

### CHARINDEX(...) = 1 is really a prefix match

**Noncompliant code example**

```sql
CREATE TABLE dbo.Products
(
    ProductId INT          NOT NULL PRIMARY KEY,
    Code      NVARCHAR(50) NOT NULL
);
CREATE INDEX IX_Products_Code ON dbo.Products(Code);

SELECT ProductId
FROM dbo.Products
WHERE CHARINDEX('AB-', Code) = 1;
```

CHARINDEX(...) is computed per row before the comparison, so IX\_Products\_Code can't be seeked, even though the question being asked is really just a prefix match.

**Compliant solution**

```sql
SELECT ProductId
FROM dbo.Products
WHERE Code LIKE 'AB-%';
```

The same rows, expressed as a prefix LIKE pattern - Code is now bare, and the optimizer can seek IX\_Products\_Code.

### A genuine substring search has no sargable rewrite

**Noncompliant code example**

```sql
CREATE TABLE dbo.Products
(
    ProductId INT          NOT NULL PRIMARY KEY,
    Code      NVARCHAR(50) NOT NULL
);
CREATE INDEX IX_Products_Code ON dbo.Products(Code);

SELECT ProductId
FROM dbo.Products
WHERE CHARINDEX('AB', Code) > 0;
```

Asking whether 'AB' appears ANYWHERE in Code (not necessarily at the start) is a genuine substring search - there is no LIKE-prefix rewrite that means the same thing, so this stays a full scan under a standard B-tree index. A full-text index (CONTAINS/FREETEXT) is the supported way to make this kind of search seekable at scale.

## Verified by an automated test

This exact pattern also has a real, checked-in regression fixture in this tool's own test suite:

`tests/SilentScan.Tests/fixtures/tier1/CHARINDEX_PREFIX_MATCH_fires.sql`

```sql
-- Source: Microsoft Learn Q&A forum, "Charindex very bad performance" - a real user reporting
-- CHARINDEX(x, col) in a WHERE clause causing a full scan on a large table. This fixture uses
-- the specific = 1 prefix-match shape (rewritable to LIKE 'x%'), the differentiator this rule
-- exists to surface.
CREATE TABLE dbo.Customers
(
    CustomerId INT NOT NULL PRIMARY KEY,
    Code       VARCHAR(50) NOT NULL
);
GO
CREATE INDEX IX_Customers_Code ON dbo.Customers(Code);
GO

SELECT CustomerId
FROM dbo.Customers
WHERE CHARINDEX('AB', Code) = 1;
```

`tests/SilentScan.Tests/fixtures/tier1/CHARINDEX_SUBSTRING_fires.sql`

```sql
-- Near-miss sibling of CHARINDEX_PREFIX_MATCH_fires.sql, same real-world source (MS Learn forum
-- "Charindex very bad performance"): CHARINDEX(x, col) > 0 is a genuine substring search - it
-- still fires (still wraps the column, still non-sargable), but unlike the = 1 prefix-match
-- case, no sargable rewrite exists for it. Both must fire; only the Detail/remediation differs.
CREATE TABLE dbo.Customers
(
    CustomerId INT NOT NULL PRIMARY KEY,
    Code       VARCHAR(50) NOT NULL
);
GO
CREATE INDEX IX_Customers_Code ON dbo.Customers(Code);
GO

SELECT CustomerId
FROM dbo.Customers
WHERE CHARINDEX('AB', Code) > 0;
```

`tests/SilentScan.Tests/fixtures/tier1/LEFT_PREFIX_MATCH_fires.sql`

```sql
-- No confirmed distinct real-world bug report found for this exact shape (only opinion pieces
-- illustrating the general "LEFT(col, n) is not sargable" pattern, no independent user-reported
-- repro) - explicitly authored per CLAUDE.md's rare-exception allowance. The pattern itself
-- (LEFT(col, n) = 'x' with LEN('x') = n, exactly equivalent to col LIKE 'x%') is textbook,
-- well-documented T-SQL.
CREATE TABLE dbo.Products
(
    ProductId INT NOT NULL PRIMARY KEY,
    Sku       VARCHAR(20) NOT NULL
);
GO
CREATE INDEX IX_Products_Sku ON dbo.Products(Sku);
GO

SELECT ProductId
FROM dbo.Products
WHERE LEFT(Sku, 3) = 'ABC';
```

---

Generated by `silentscan rules-doc` from RuleCatalog/RuleDocs - do not hand-edit.
