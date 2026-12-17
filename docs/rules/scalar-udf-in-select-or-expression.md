---
title: "In Select Or Expression - SilentScan rules"
description: "A scalar UDF is called outside any predicate (SELECT list, ORDER BY, GROUP BY, SET/variable assignment) - per-row execution and (pre-2019, or non-inlineable T-SQL function, or a CLR function with data access) a forced-serial plan, but sargability is unaffected; a CLR function without data access leaves the plan parallel."
---

[SilentScan](../index.md) / [All rules](../rules.md) / [Plan shape &amp; parallelism](../rules.md#plan-shape)

# In Select Or Expression

`silentscan/scalar-udf/in-select-or-expression`

A medium-confidence or low-confidence finding of this same rule links here too - only the finding's certainty differs, not the underlying issue.

## Why is this an issue?

A scalar UDF is called outside any predicate (SELECT list, ORDER BY, GROUP BY, SET/variable assignment) - per-row execution and (pre-2019, or non-inlineable T-SQL function, or a CLR function with data access) a forced-serial plan, but sargability is unaffected; a CLR function without data access leaves the plan parallel. Also reported for an otherwise inlineable function when the same statement holds more than 100 scalar UDF references in total: oracle-confirmed the engine then inlines none of them, so every reference runs per row and the plan is forced serial.

A scalar UDF called outside any predicate - in the SELECT list, an ORDER BY or GROUP BY expression, or a SET/variable assignment - doesn't cost the query its sargability, since there's no index seek being defeated here in the first place. What it still costs is per-row execution: unless the engine can prove the function meets SQL Server 2019+'s scalar UDF inlining requirements, every row the SELECT list (or ORDER BY/GROUP BY expression) touches triggers a separate invocation of the function as its own routine, with its own execution context switch, rather than being evaluated as part of the row's expression tree the way a built-in function or arithmetic operator would be. And exactly as with a predicate invocation, on any engine before 2019 - or on 2019+ when the function fails an inlining precondition - that per-row invocation forces the entire surrounding plan serial, so a query that would otherwise parallelize across a large table runs single-threaded purely because of one function call in its projection. A CLR scalar function without data access is the exception: it runs per row but leaves the plan parallel.

Brent Ozar's benchmark of exactly this shape - a scalar UDF concatenating and NULL-coalescing two string columns in a SELECT list, nothing in a WHERE clause at all - is a useful gut check for how far this can go: what looks like a purely cosmetic formatting helper, called only in the output columns of a TOP 100 query, still measurably slows the query down, because "no predicate" doesn't mean "no per-row cost" - it only means the cost isn't compounding with a lost index seek.

## How can I fix it?

Where the function body is a single expression, check it against SQL Server 2019+'s scalar UDF inlining requirements - a function that already qualifies may resolve this without any rewrite once the target engine is 2019 or later. Where it doesn't qualify, or the target engine is fixed below 2019, inline the function's expression directly into the SELECT list (or ORDER BY/GROUP BY expression, or assignment) in place of the function call.

### A scalar UDF formatting a display column, called only in the SELECT list

**Noncompliant code example**

```sql
CREATE FUNCTION dbo.FormatUsername(@DisplayName NVARCHAR(40), @Location NVARCHAR(100))
RETURNS NVARCHAR(200)
AS
BEGIN
    DECLARE @Output NVARCHAR(200) = @DisplayName;
    WHILE LEN(@Output) < 20
    BEGIN
        SET @Output = @Output + N'.';
    END;
    RETURN @Output + N' from ' + COALESCE(@Location, N'Earth, probably');
END;
GO
SELECT TOP 100 dbo.FormatUsername(DisplayName, Location), Reputation
FROM dbo.Users
ORDER BY Reputation DESC;
```

FormatUsername's body contains a WHILE loop, so it doesn't qualify for 2019+ inlining - every one of the 100 output rows triggers a separate routine invocation purely to build a display string, with nothing in the WHERE clause even involved.

**Compliant solution**

```sql
SELECT TOP 100 DisplayName + N' from ' + COALESCE(Location, N'Earth, probably'), Reputation
FROM dbo.Users
ORDER BY Reputation DESC;
```

The formatting logic is inlined directly into the SELECT list - it's evaluated as an ordinary expression per row, with no separate function invocation and no risk of forcing the plan serial.

## Verified by an automated test

This exact pattern also has a real, checked-in regression fixture in this tool's own test suite:

`tests/SilentScan.Tests/fixtures/scalar_udf/SELECT_LIST_fires.sql`

```sql
-- Source: Brent Ozar Unlimited, "How Scalar User-Defined Functions Slow Down Queries"
-- https://www.brentozar.com/archive/2020/11/how-scalar-user-defined-functions-slow-down-queries/
-- dbo.FormatUsername is the article's own example, called against the Stack Overflow database's
-- Users table exactly as shown there - per-row execution and forced-serial cost even though this
-- particular call site never appears in a predicate.
CREATE FUNCTION dbo.FormatUsername
    (@DisplayName NVARCHAR(40), @Location NVARCHAR(100))
RETURNS NVARCHAR(200) AS
BEGIN
    DECLARE @Output NVARCHAR(200);
    SET @Output = @DisplayName + N' from ' + COALESCE(@Location, N'Earth, probably');
    RETURN @Output;
END;
GO
CREATE TABLE dbo.Users
(
    Id INT NOT NULL PRIMARY KEY,
    DisplayName NVARCHAR(40) NOT NULL,
    Location NVARCHAR(100) NULL,
    Reputation INT NOT NULL
);
GO
SELECT TOP 100 dbo.FormatUsername(DisplayName, Location), Reputation, Id
FROM dbo.Users
ORDER BY Reputation DESC;
```

`tests/SilentScan.Tests/fixtures/scalar_udf/SELECT_LIST_clean.sql`

```sql
-- Near-miss for SELECT_LIST_fires.sql: an inline TVF referenced in FROM reads identically to a
-- scalar UDF call syntactically (schema.name(args)), but it is never in the scalar-UDF catalog
-- registry (TryGetScalarUdfInfo), so it must never be mistaken for one here - that distinction
-- belongs entirely to the MSTVF-as-fence stream instead.
CREATE FUNCTION dbo.itvf_ActiveUsers()
RETURNS TABLE
AS
RETURN (SELECT Id, DisplayName FROM dbo.Users WHERE Reputation > 0);
GO
CREATE TABLE dbo.Users
(
    Id INT NOT NULL PRIMARY KEY,
    DisplayName NVARCHAR(40) NOT NULL,
    Reputation INT NOT NULL
);
GO
SELECT Id, DisplayName FROM dbo.itvf_ActiveUsers();
```

---

Generated by `silentscan rules-doc` from RuleCatalog/RuleDocs - do not hand-edit.
