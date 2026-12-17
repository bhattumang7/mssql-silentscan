---
title: "Function Wrapped Column - SilentScan rules"
description: "A column is wrapped in a function call inside a predicate, preventing an index seek."
---

[SilentScan](../index.md) / [All rules](../rules.md) / [Sargability &amp; index shape](../rules.md#sargability)

# Function Wrapped Column

`silentscan/tier1/function-wrapped-column`

A medium-confidence or low-confidence finding of this same rule links here too - only the finding's certainty differs, not the underlying issue.

## Why is this an issue?

A column is wrapped in a function call inside a predicate, preventing an index seek. Fires when wrapped column predicate. Never fires when IIF compared with 1 is rewritten to its condition, leaving the column bare; IIF compared as not zero is rewritten to its condition, leaving the column bare; an IS NOT DISTINCT FROM predicate already seeks the key, so the wrapped column is only a residual; residual beside a key seek; a bare column with a prefix LIKE pattern; the wrapped expression is the definition of an indexed computed column of the table, which the optimizer matches to seek that column's index.

SQL Server's optimizer can only use a B-tree index to seek directly to matching rows when it can compare the index key's own stored bytes against a value without first transforming them. A nonclustered index on a column stores that column's values in sorted order; the engine walks the B-tree by comparing the search value against the stored key, descending toward the match. That comparison only works if the stored key itself is what's being compared. The moment a predicate wraps the column in a function - YEAR(SomeDate), ISNULL(Age, 0), UPPER(Name), any of it - the expression the predicate actually evaluates is the function's OUTPUT, not the column's stored value. The index has no entries sorted by that output; it only has entries sorted by the raw column. So the optimizer can't seek through it at all for this predicate, and falls back to a full index or table scan, evaluating the function once per row to find matches.

This is easy to miss because the code still looks like it's using an indexed column - the WHERE clause names the column directly. But the instant it's inside a function call, from the engine's point of view the predicate is against a computed value with no supporting index, and the query pays for a full scan on every execution regardless of table size. On a small table this is invisible; on a table with millions of rows it is the single most common cause of an unexplained slow query in production. The fix is almost always the same shape: move the transformation off the column and onto the comparison side instead, so the column itself is compared directly against something an index can seek to.

The finding is withheld when the wrap costs nothing: a column that is a key of no index, or one the catalog cannot resolve, has no seek to lose and is not reported, and a wrapped predicate sitting next to a bare equality or range predicate on the same indexed column (joined by AND) is not reported at all, because the bare predicate still drives the seek and the wrapped one is applied afterwards as a residual filter. A bare predicate on the other side of an OR does not help, and the wrap is still reported.

The finding is also withheld when the engine folds the wrapper away before it looks for a seek: IIF or CASE whose condition is a comparison of two numeric literals (so only one branch is ever chosen), CASE, IIF or COALESCE whose every result is the same column, CHOOSE with a literal index, NULLIF(column, NULL), and ISNULL over a NOT NULL column all leave the bare column, provided the branches that are not chosen do not change the expression's data type.

## How can I fix it?

The general technique is called sargability (from "Search ARGument ABLE"): rewrite the predicate so the column appears bare on one side of the comparison, with any transformation pushed onto the constant/parameter side instead, which the optimizer can evaluate once at compile time rather than once per row.

For a date-part function like YEAR(SomeDate) = 2018, the fix is a literal date range: SomeDate &gt;= '20180101' AND SomeDate &lt; '20190101'. Both bounds are plain comparisons against the raw column, so the optimizer can seek to the first matching row and scan forward only through the matching range.

For ISNULL(Age, 0) = 0, rewrite as Age = 0 OR Age IS NULL - logically identical (a NULL Age or an Age of 0 both match), but now Age appears unwrapped on both branches, so each branch can seek independently.

For CASE/COALESCE/IIF wrapping the column, the same principle applies: work out what set of raw-column conditions the wrapped expression is equivalent to, and write that directly instead of relying on the engine to evaluate the function per row.

### An arithmetic function forces a scan

**Noncompliant code example**

```sql
CREATE TABLE dbo.Accounts
(
    AccountId INT NOT NULL PRIMARY KEY,
    Balance   INT NOT NULL
);
CREATE INDEX IX_Accounts_Balance ON dbo.Accounts(Balance);

SELECT AccountId
FROM dbo.Accounts
WHERE ABS(Balance) = 100;
```

ABS(Balance) must be evaluated per row before it can be compared to 100 - the index on Balance is never consulted, and the engine scans every row in the table.

**Compliant solution**

```sql
SELECT AccountId
FROM dbo.Accounts
WHERE Balance = 100 OR Balance = -100;
```

Balance now appears bare in both branches - the optimizer can seek IX\_Accounts\_Balance for each value directly.

### ISNULL wrapping the column

**Noncompliant code example**

```sql
CREATE TABLE dbo.Users
(
    UserId INT NOT NULL PRIMARY KEY,
    Age    INT NULL
);
CREATE INDEX IX_Users_Age ON dbo.Users(Age);

SELECT UserId
FROM dbo.Users
WHERE ISNULL(Age, 0) = 0;
```

ISNULL(Age, 0) produces a new value per row before the comparison runs, so IX\_Users\_Age can't be seeked.

**Compliant solution**

```sql
SELECT UserId
FROM dbo.Users
WHERE Age = 0 OR Age IS NULL;
```

Logically identical, but Age is now bare in both branches, so the optimizer can seek IX\_Users\_Age for each.

## Verified by an automated test

This exact pattern also has a real, checked-in regression fixture in this tool's own test suite:

`tests/SilentScan.Tests/fixtures/tier1/FUNCTION_WRAPPED_COLUMN_fires.sql`

```sql
-- Source: "If You Can't Index It, It's Probably Not SARGable" - Brent Ozar
-- https://www.brentozar.com/archive/2018/03/cant-index-probably-not-sargable/
-- You can't build an index on YEAR(SomeDate); the engine must evaluate YEAR()
-- per row, so a predicate like this can't seek even with an index on SomeDate.
CREATE TABLE dbo.Orders
(
    OrderId   INT      NOT NULL PRIMARY KEY,
    SomeDate  DATETIME NOT NULL
);
GO
CREATE INDEX IX_Orders_SomeDate ON dbo.Orders(SomeDate);
GO

SELECT OrderId
FROM dbo.Orders
WHERE YEAR(SomeDate) = 2018;
```

`tests/SilentScan.Tests/fixtures/tier1/FUNCTION_WRAPPED_COLUMN_clean.sql`

```sql
-- Near-miss for FUNCTION_WRAPPED_COLUMN: the sargable rewrite of the same
-- predicate from the Brent Ozar article this rule is sourced from
-- (https://www.brentozar.com/archive/2018/03/cant-index-probably-not-sargable/).
-- The date range form lets the engine seek on SomeDate directly - no function
-- wraps the column, so this must NOT fire.
CREATE TABLE dbo.Orders
(
    OrderId   INT      NOT NULL PRIMARY KEY,
    SomeDate  DATETIME NOT NULL
);
GO
CREATE INDEX IX_Orders_SomeDate ON dbo.Orders(SomeDate);
GO

SELECT OrderId
FROM dbo.Orders
WHERE SomeDate >= '20180101' AND SomeDate < '20190101';
```

`tests/SilentScan.Tests/fixtures/tier1/FUNCTION_WRAPPED_COLUMN_isnull_fires.sql`

```sql
-- Source: "Can Non-SARGable Predicates Ever Seek?" - Brent Ozar
-- https://www.brentozar.com/archive/2018/06/can-non-sargable-predicates-ever-seek/
-- ISNULL(Age, 0) = 0 forces a scan; the sargable rewrite is
-- "WHERE Age = 0 OR Age IS NULL", which restores two index seeks.
CREATE TABLE dbo.Users
(
    UserId INT NOT NULL PRIMARY KEY,
    Age    INT NULL
);
GO
CREATE INDEX IX_Users_Age ON dbo.Users(Age);
GO

SELECT UserId
FROM dbo.Users AS u
WHERE ISNULL(u.Age, 0) = 0;
```

`tests/SilentScan.Tests/fixtures/tier1/FUNCTION_WRAPPED_COLUMN_isnull_clean.sql`

```sql
-- Near-miss sibling of FUNCTION_WRAPPED_COLUMN_isnull_fires.sql: the sargable rewrite from
-- the same Brent Ozar article this rule is sourced from
-- (https://www.brentozar.com/archive/2018/06/can-non-sargable-predicates-ever-seek/).
-- "Age = 0 OR Age IS NULL" is logically equivalent to ISNULL(Age, 0) = 0 but leaves Age
-- unwrapped on both branches, so the engine can seek. Must NOT fire.
CREATE TABLE dbo.Users
(
    UserId INT NOT NULL PRIMARY KEY,
    Age    INT NULL
);
GO
CREATE INDEX IX_Users_Age ON dbo.Users(Age);
GO

SELECT UserId
FROM dbo.Users AS u
WHERE u.Age = 0 OR u.Age IS NULL;
```

`tests/SilentScan.Tests/fixtures/tier1/FUNCTION_WRAPPED_COLUMN_case_when_test_fires.sql`

```sql
-- Source: "Is CASE..WHEN..THEN sargable ?" - Microsoft Q&A (answered by Erland Sommarskog,
-- SQL Server MVP: "Correct. CASE expressions are not sargable. Very few expressions where an
-- indexed column is entangled in an expression of any sort can lead to Index Seek.")
-- https://learn.microsoft.com/en-us/answers/questions/960508/is-case-when-then-sargable
-- The thread's own measured repro:
--   SELECT * FROM [dbo].[Mobile] WHERE ((CASE WHEN ([MobileNumber] = '123456789')
--     THEN CAST(1 AS BIT) END) = 1)
-- ran as an index scan (199 logical reads) vs. a plain `WHERE MobileNumber = '123456789'`
-- seek (122 logical reads). MobileNumber is wrapped in the CASE's own WHEN test, not its THEN
-- value - the shape this fixture is named for and the one Tier-1 must search for specifically
-- (a naive "only check THEN/ELSE" implementation would miss this exact, documented repro).
CREATE TABLE dbo.Mobile
(
    Id           INT NOT NULL PRIMARY KEY,
    MobileNumber VARCHAR(20) NOT NULL
);
GO
CREATE INDEX IX_Mobile_MobileNumber ON dbo.Mobile(MobileNumber);
GO

SELECT *
FROM dbo.Mobile
WHERE (CASE WHEN (MobileNumber = '123456789') THEN CAST(1 AS BIT) END) = 1;
```

`tests/SilentScan.Tests/fixtures/tier1/FUNCTION_WRAPPED_COLUMN_case_when_test_clean.sql`

```sql
-- Near-miss sibling of FUNCTION_WRAPPED_COLUMN_case_when_test_fires.sql: the sargable rewrite
-- the same Microsoft Q&A thread measures as an index seek (122 logical reads) -
-- https://learn.microsoft.com/en-us/answers/questions/960508/is-case-when-then-sargable -
-- the plain, unwrapped comparison with no CASE at all. Must NOT fire.
CREATE TABLE dbo.Mobile
(
    Id           INT NOT NULL PRIMARY KEY,
    MobileNumber VARCHAR(20) NOT NULL
);
GO
CREATE INDEX IX_Mobile_MobileNumber ON dbo.Mobile(MobileNumber);
GO

SELECT *
FROM dbo.Mobile
WHERE MobileNumber = '123456789';
```

`tests/SilentScan.Tests/fixtures/tier1/FUNCTION_WRAPPED_COLUMN_json_value_fires.sql`

```sql
-- Corrections-to-shipped-work: JSON_VALUE(col, '$.path') false-positives the blanket
-- function-wrapped-column rule when no matching indexed computed column exists to seek on.
-- No computed column here at all, so this really is non-sargable - must fire.
CREATE TABLE dbo.Orders
(
    OrderId INT NOT NULL PRIMARY KEY,
    Payload NVARCHAR(MAX) NOT NULL
);
GO

SELECT OrderId
FROM dbo.Orders
WHERE JSON_VALUE(Payload, '$.status') = 'ACTIVE';
```

`tests/SilentScan.Tests/fixtures/tier1/FUNCTION_WRAPPED_COLUMN_json_value_clean.sql`

```sql
-- Near-miss sibling of FUNCTION_WRAPPED_COLUMN_json_value_fires.sql: an indexed computed
-- column defined as the EXACT SAME JSON_VALUE(Payload, '$.status') expression lets the engine
-- substitute the call and seek on it (SQL Server 2016+). Must NOT fire.
CREATE TABLE dbo.Orders
(
    OrderId INT NOT NULL PRIMARY KEY,
    Payload NVARCHAR(MAX) NOT NULL,
    StatusVal AS JSON_VALUE(Payload, '$.status')
);
GO
CREATE INDEX IX_Orders_StatusVal ON dbo.Orders(StatusVal);
GO

SELECT OrderId
FROM dbo.Orders
WHERE JSON_VALUE(Payload, '$.status') = 'ACTIVE';
```

---

Generated by `silentscan rules-doc` from RuleCatalog/RuleDocs - do not hand-edit.
