---
title: "Case Fold On Column - SilentScan rules"
description: "UPPER/LOWER wraps a column inside a predicate, forcing a scan under any collation - remediation differs by whether the column's real collation is case-sensitive."
---

[SilentScan](../index.md) / [All rules](../rules.md) / [Sargability &amp; index shape](../rules.md#sargability)

# Case Fold On Column

`silentscan/tier1/case-fold-on-column`

A medium-confidence or low-confidence finding of this same rule links here too - only the finding's certainty differs, not the underlying issue.

## Why is this an issue?

UPPER/LOWER wraps a column inside a predicate, forcing a scan under any collation - remediation differs by whether the column's real collation is case-sensitive. Fires when upper wrapped column. Never fires when indexed computed column matches.

UPPER(Name) = 'SMITH' or LOWER(Email) = @email is a habit carried over from languages and databases where string comparison is case-sensitive by default and case-folding is how you make a comparison case-insensitive. SQL Server usually isn't one of those databases: the default collation for most SQL Server installations and columns (anything ending in \_CI, "case-insensitive") already treats 'Smith' and 'SMITH' as equal for comparison purposes, with no function call needed. Wrapping the column in UPPER/LOWER anyway doesn't change which rows match under a case-insensitive collation - it changes nothing about the result - but it does the same thing every other function-wrapped-column pattern does: it forces the engine to evaluate the function on every row before comparing, defeating any index seek on the raw column.

The fix genuinely depends on the column's real collation, which is why this rule's remediation branches on it rather than giving one blanket answer. Under a case-insensitive collation, the UPPER/LOWER call is pure overhead with no semantic effect - delete it. Under a case-sensitive collation (\_CS, deliberately chosen for a column that needs to distinguish "Smith" from "SMITH" as different values), the UPPER/LOWER call is doing real work by changing the comparison's semantics, and simply deleting it would change which rows match - a genuinely different rewrite is needed there.

## How can I fix it?

First determine the column's actual collation (sys.columns.collation\_name, or sp\_help on the table). If it's case-insensitive (the common case), delete the UPPER/LOWER wrap entirely - the comparison already ignores case, and the column is now bare for the optimizer to seek on. If the collation is genuinely case-sensitive and the case-insensitive comparison is intentional, either apply a case-insensitive COLLATE clause to the LITERAL/parameter side of the comparison instead of the column (col = 'Smith' COLLATE SQL\_Latin1\_General\_CP1\_CI\_AS), or maintain a separate indexed computed column holding the case-folded value and compare against that instead.

### UPPER() on a case-insensitive column is pure overhead

**Noncompliant code example**

```sql
CREATE TABLE dbo.Customers
(
    CustomerId INT           NOT NULL PRIMARY KEY,
    Name       NVARCHAR(100) COLLATE SQL_Latin1_General_CP1_CI_AS NOT NULL
);
CREATE INDEX IX_Customers_Name ON dbo.Customers(Name);

SELECT CustomerId
FROM dbo.Customers
WHERE UPPER(Name) = 'SMITH';
```

The column's own collation (CI = case-insensitive) already matches 'Smith' against 'SMITH' with no function call - UPPER(Name) changes nothing about the result but forces a per-row evaluation that defeats IX\_Customers\_Name.

**Compliant solution**

```sql
SELECT CustomerId
FROM dbo.Customers
WHERE Name = 'SMITH';
```

Identical result under the column's own case-insensitive collation, with Name now bare for the index to seek on.

## Verified by an automated test

This exact pattern also has a real, checked-in regression fixture in this tool's own test suite:

`tests/SilentScan.Tests/fixtures/tier1/CASE_FOLD_ON_COLUMN_fires.sql`

```sql
-- No confirmed distinct real-world bug repro found for this exact shape (only general advisory
-- blog posts recommending COLLATE over UPPER()/LOWER() in a predicate, e.g. makolyte's T-SQL
-- performance tips) - explicitly authored per CLAUDE.md's rare-exception allowance for a
-- syntactic-only rule with no internet-sourced repro. The pattern itself (UPPER(col) = 'X') is
-- ubiquitous, textbook non-sargable T-SQL.
CREATE TABLE dbo.Users
(
    UserId INT NOT NULL PRIMARY KEY,
    Email  VARCHAR(100) NOT NULL
);
GO
CREATE INDEX IX_Users_Email ON dbo.Users(Email);
GO

SELECT UserId
FROM dbo.Users
WHERE UPPER(Email) = 'USER@EXAMPLE.COM';
```

`tests/SilentScan.Tests/fixtures/tier1/CASE_FOLD_ON_COLUMN_clean.sql`

```sql
-- Near-miss sibling of CASE_FOLD_ON_COLUMN_fires.sql: an indexed computed column defined as the
-- EXACT SAME UPPER(Email) expression lets the engine substitute the call and seek on it, the
-- same precision guard already shipped for JSON_VALUE (ComputedColumnMatcher, generalized from
-- JsonComputedColumnMatcher). Must NOT fire.
CREATE TABLE dbo.Users
(
    UserId INT NOT NULL PRIMARY KEY,
    Email  VARCHAR(100) NOT NULL,
    EmailUpper AS UPPER(Email)
);
GO
CREATE INDEX IX_Users_EmailUpper ON dbo.Users(EmailUpper);
GO

SELECT UserId
FROM dbo.Users
WHERE UPPER(Email) = 'USER@EXAMPLE.COM';
```

---

Generated by `silentscan rules-doc` from RuleCatalog/RuleDocs - do not hand-edit.
