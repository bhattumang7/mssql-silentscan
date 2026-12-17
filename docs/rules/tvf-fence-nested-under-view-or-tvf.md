---
title: "Nested Under View Or TVF - SilentScan rules"
description: "A view or inline TVF referenced here is itself, transitively, built over a multi-statement/CLR TVF - the fence and its fabricated cardinality estimate are inherited invisibly through however many layers sit between."
---

[SilentScan](../index.md) / [All rules](../rules.md) / [Plan shape &amp; parallelism](../rules.md#plan-shape)

# Nested Under View Or TVF

`silentscan/tvf-fence/nested-under-view-or-tvf`

A medium-confidence or low-confidence finding of this same rule links here too - only the finding's certainty differs, not the underlying issue.

## Why is this an issue?

A view or inline TVF referenced here is itself, transitively, built over a multi-statement/CLR TVF - the fence and its fabricated cardinality estimate are inherited invisibly through however many layers sit between. Reported when the connected database's compatibility level is known and either is below 140, or the database has switched INTERLEAVED\_EXECUTION\_TVF off, or the reference sits where interleaved execution does not apply: a data modification, SELECT INTO, a cursor declaration, an IF or WHILE predicate, or a statement whose hint disables it. In a read-only SELECT from level 140 on it gives the multi-statement TVF its real row count.

A view or inline TVF is transparent to the optimizer - its defining query is expanded into the calling query's text before optimization runs, so referencing a view looks, cost-wise, exactly like writing its definition out by hand. That transparency is exactly what makes it dangerous here: if the view's own definition joins or applies a multi-statement table-valued function, the fixed, fabricated cardinality estimate that function produces (1 row legacy CE / 100 rows 2014+ CE, with the function body itself invisible to the optimizer) is inherited by every query that touches the view, whether or not the caller has any idea the view depends on a TVF at all.

This is the same mechanism as a direct call to a multi-statement TVF or a MSTVF sitting in a FROM/JOIN clause, but one layer removed, and that removal is what makes it easy to ship: the query that finally trips over the bad estimate reads `SELECT ... FROM dbo.vw_CustomerTier`, with no function name anywhere in sight. A reviewer checking that query for TVF usage finds nothing to flag. The fence has to be traced through the view's own definition - and, if that view itself selects from another view, through however many additional layers sit in between - before the actual cause of the bad estimate becomes visible.

This finding is reported when the connected database is below compatibility level 140: oracle-confirmed on SQL Server 2022, from level 140 on, interleaved execution gives a multi-statement TVF behind a view its real row count in the actual plan, so the fixed estimate is no longer inherited. A database that has switched the INTERLEAVED\_EXECUTION\_TVF database scoped configuration off keeps the fixed estimate at any level, and is reported as well. So does a reference in a data modification, SELECT INTO, a cursor declaration, an IF or WHILE predicate, or a statement whose hint disables interleaved execution: only a read-only SELECT gets the real count.

## How can I fix it?

Trace the view (or inline TVF) down to whichever underlying object is a multi-statement TVF, a `CROSS`/`OUTER APPLY` against one, or a MSTVF in a FROM/JOIN, and apply the same fix that would apply if the call were written directly: rewrite the multi-statement TVF as a single-statement inline TVF (`RETURN (SELECT ...)`, no `BEGIN...END` block), or inline the underlying logic as a derived table/CTE. Once the nested object no longer hides an opaque, un-costed body, the view built on top of it inherits accurate cardinality estimates the same way it inherited the bad ones.

### A view quietly wraps a multi-statement TVF call

**Noncompliant code example**

```sql
ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 130;
GO
CREATE TABLE dbo.Customers (CustomerId INT NOT NULL PRIMARY KEY, Name VARCHAR(100) NOT NULL);

GO
CREATE FUNCTION dbo.fn_CustomerTier(@CustomerId INT)
RETURNS @Tier TABLE (TierName VARCHAR(20))
AS
BEGIN
    INSERT INTO @Tier (TierName) SELECT 'Gold';
    RETURN;
END;
GO
CREATE VIEW dbo.vw_CustomerTier AS
SELECT c.CustomerId, t.TierName
FROM dbo.Customers c
CROSS APPLY dbo.fn_CustomerTier(c.CustomerId) t;
GO
SELECT CustomerId, TierName
FROM dbo.vw_CustomerTier;
```

Nothing in the final query names fn\_CustomerTier, but vw\_CustomerTier's own definition does - the view's expansion carries the same fixed cardinality estimate and per-row re-execution as calling the function directly.

**Compliant solution**

```sql
CREATE TABLE dbo.Customers (CustomerId INT NOT NULL PRIMARY KEY, Name VARCHAR(100) NOT NULL);
GO
CREATE FUNCTION dbo.fn_CustomerTier(@CustomerId INT)
RETURNS TABLE
AS
RETURN (SELECT 'Gold' AS TierName);
GO
CREATE VIEW dbo.vw_CustomerTier AS
SELECT c.CustomerId, t.TierName
FROM dbo.Customers c
CROSS APPLY dbo.fn_CustomerTier(c.CustomerId) t;
```

Once fn\_CustomerTier is an inline TVF, its RETURN query expands into the view's own expansion - the whole chain optimizes as one query with real cardinality estimates, with nothing left opaque for the view to inherit.

## Verified by an automated test

This exact pattern also has a real, checked-in regression fixture in this tool's own test suite:

`tests/SilentScan.Tests/fixtures/tvf_fence/NESTED_UNDER_VIEW_OR_TVF_fires.sql`

```sql
-- Source: "Query Performance and multi-statement table valued functions" - Microsoft Community
-- Hub (SQL Server Support blog)
-- https://techcommunity.microsoft.com/blog/sqlserversupport/query-performance-and-multi-statement-table-valued-functions/316226
-- Documents the "permissions function wrapped in a view" shape this fixture reproduces: a view
-- that looks like an ordinary object at its own call sites secretly wraps a multi-statement TVF,
-- so every consumer of the view inherits the fence invisibly - the call site here
-- (FROM dbo.vw_CustomerTier) names something that reads exactly like a harmless view.
CREATE TABLE dbo.Customers
(
    CustomerId INT NOT NULL PRIMARY KEY,
    Name       VARCHAR(100) NOT NULL
);
GO
CREATE FUNCTION dbo.fn_CustomerTier(@CustomerId INT)
RETURNS @Tier TABLE (TierName VARCHAR(20))
AS
BEGIN
    INSERT INTO @Tier (TierName)
    SELECT 'Gold';
    RETURN;
END;
GO
CREATE VIEW dbo.vw_CustomerTier
AS
SELECT c.CustomerId, t.TierName
FROM dbo.Customers c
CROSS APPLY dbo.fn_CustomerTier(c.CustomerId) t;
GO

SELECT CustomerId, TierName
FROM dbo.vw_CustomerTier;
```

`tests/SilentScan.Tests/fixtures/tvf_fence/NESTED_UNDER_VIEW_OR_TVF_clean.sql`

```sql
-- Near-miss for NESTED_UNDER_VIEW_OR_TVF_fires.sql: an ordinary view over a real base table,
-- with no multi-statement/CLR TVF anywhere in its own definition - must not be reported as
-- inheriting a fence it never had.
CREATE TABLE dbo.Customers
(
    CustomerId INT NOT NULL PRIMARY KEY,
    Name       VARCHAR(100) NOT NULL
);
GO
CREATE VIEW dbo.vw_CustomerNames
AS
SELECT c.CustomerId, c.Name
FROM dbo.Customers c;
GO

SELECT CustomerId, Name
FROM dbo.vw_CustomerNames;
```

---

Generated by `silentscan rules-doc` from RuleCatalog/RuleDocs - do not hand-edit.
