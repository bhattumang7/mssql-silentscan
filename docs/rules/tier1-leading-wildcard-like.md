---
title: "Leading Wildcard LIKE - SilentScan rules"
description: "A LIKE predicate on a column has a pattern the engine cannot turn into a literal prefix (it starts with a wildcard or with a bracket set it cannot use), forcing a full scan."
---

[SilentScan](../index.md) / [All rules](../rules.md) / [Sargability &amp; index shape](../rules.md#sargability)

# Leading Wildcard LIKE

`silentscan/tier1/leading-wildcard-like`

A medium-confidence or low-confidence finding of this same rule links here too - only the finding's certainty differs, not the underlying issue.

## Why is this an issue?

A LIKE predicate on a column has a pattern the engine cannot turn into a literal prefix (it starts with a wildcard or with a bracket set it cannot use), forcing a full scan.

A B-tree index on a string column is sorted by the column's value read left to right, character by character - exactly like a phone book sorted by last name. That structure lets the engine seek efficiently to any prefix: 'Smith%' can jump straight to where entries starting with "Smith" begin and scan forward only until they stop. But a pattern that starts with a wildcard - '%smith', '%son%' - gives the engine nothing to seek on, because there's no starting character to descend the B-tree toward. Every entry could potentially end in "smith" or contain "son" somewhere in the middle, regardless of what it starts with, so the engine has no choice but to scan every row and test the pattern against each one.

This is a common and reasonable thing to want - "find every customer whose name contains 'son'" is a legitimate business question - but a plain LIKE with a leading wildcard can never answer it with an index seek, no matter what index exists on the column. The cost scales with table size exactly like a table scan, because that's functionally what it is.

The engine builds the seek range from the literal characters at the start of the pattern: it reads them up to the first '%' or '\_', and treats an escaped character, or a bracket set holding one character, as a literal. A negated set such as '\[^a\]', a bracket set that is never closed ('\[ab') or has fewer than three characters left ('\[a'), and a set that starts with a character the collation does not sort as a regular one all end the prefix on the spot, so a pattern that starts with one of them is read the same way as one that starts with '%'. A set that is closed and lists regular characters, such as '\[ab\]c%', does give a range and is not reported, and neither is a pattern with an ESCAPE character that makes the first wildcard literal.

A pattern that is exactly '%' is not reported: it matches every non-NULL value, so it reads the same pages as the query with no predicate and no rewrite could seek.

## How can I fix it?

There is no rewrite of a genuine leading-wildcard search that restores a seek on a standard B-tree index - the fix is a different indexing technology, not a different predicate. SQL Server's full-text index is built for exactly this: CONTAINS/FREETEXT predicates against a full-text index can answer substring and word-boundary searches without a full scan. If the search is really only ever a suffix match (find values ENDING in a known string), and the column's content is short and bounded, a computed, indexed REVERSE(column) column can turn it back into a prefix search (REVERSE(column) LIKE REVERSE('%suffix') becomes a prefix match on the reversed data). For a genuine "contains anywhere" search at scale, full-text search is the supported path.

### A leading wildcard forces a full scan

**Noncompliant code example**

```sql
CREATE TABLE dbo.Customers
(
    CustomerId INT          NOT NULL PRIMARY KEY,
    Name       NVARCHAR(100) NOT NULL
);
CREATE INDEX IX_Customers_Name ON dbo.Customers(Name);

SELECT CustomerId
FROM dbo.Customers
WHERE Name LIKE '%son';
```

With no known starting character, the engine can't descend IX\_Customers\_Name's B-tree toward a useful starting point - every row is scanned and tested against the pattern.

## Verified by an automated test

This exact pattern also has a real, checked-in regression fixture in this tool's own test suite:

`tests/SilentScan.Tests/fixtures/tier1/LEADING_WILDCARD_LIKE_fires.sql`

```sql
-- Source: "How to Make Leading Wildcard Searches Fast" - Brent Ozar
-- https://www.brentozar.com/archive/2025/08/how-to-make-leading-wildcard-searches-fast/
-- Matching rows for '%Ozar' are scattered throughout the whole B-tree, so
-- SQL Server can't seek to a starting point - full index scan required.
CREATE TABLE dbo.Users
(
    UserId      INT           NOT NULL PRIMARY KEY,
    DisplayName NVARCHAR(40)  NOT NULL
);
GO
CREATE INDEX IX_Users_DisplayName ON dbo.Users(DisplayName);
GO

SELECT UserId
FROM dbo.Users
WHERE DisplayName LIKE '%Ozar';
```

`tests/SilentScan.Tests/fixtures/tier1/LEADING_WILDCARD_LIKE_clean.sql`

```sql
-- Near-miss for LEADING_WILDCARD_LIKE: a trailing-wildcard search over the
-- same column/article this rule is sourced from
-- (https://www.brentozar.com/archive/2025/08/how-to-make-leading-wildcard-searches-fast/).
-- A trailing wildcard keeps the prefix fixed, so the engine can seek to
-- 'Ozar' and scan forward - must NOT fire.
CREATE TABLE dbo.Users
(
    UserId      INT           NOT NULL PRIMARY KEY,
    DisplayName NVARCHAR(40)  NOT NULL
);
GO
CREATE INDEX IX_Users_DisplayName ON dbo.Users(DisplayName);
GO

SELECT UserId
FROM dbo.Users
WHERE DisplayName LIKE 'Ozar%';
```

---

Generated by `silentscan rules-doc` from RuleCatalog/RuleDocs - do not hand-edit.
