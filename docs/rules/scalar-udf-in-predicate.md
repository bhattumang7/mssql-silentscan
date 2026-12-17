---
title: "In Predicate - SilentScan rules"
description: "A scalar UDF is called in a WHERE/JOIN ON/HAVING/MERGE ON predicate conjunct that references a column (a column-free conjunct is evaluated once and is not reported, nor is a column-free UDF call of the same type equated in a WHERE conjunct to the sole key column of a unique index, which the optimizer seeks on, evaluating the UDF once) - per-row execution (also when the statement holds more than 100 scalar UDF references in total, which the engine then never inlines), non-sargable, and (pre-2019, on a database that has switched TSQL_SCALAR_UDF_INLINING off, or on any engine when the UDF proves non-inlineable) forces the whole plan serial (a CLR function forces it only when the function has data access; a CLR function without data access runs per row but leaves the plan parallel)."
---

[SilentScan](../index.md) / [All rules](../rules.md) / [Plan shape &amp; parallelism](../rules.md#plan-shape)

# In Predicate

`silentscan/scalar-udf/in-predicate`

A medium-confidence or low-confidence finding of this same rule links here too - only the finding's certainty differs, not the underlying issue.

## Why is this an issue?

A scalar UDF is called in a WHERE/JOIN ON/HAVING/MERGE ON predicate conjunct that references a column (a column-free conjunct is evaluated once and is not reported, nor is a column-free UDF call of the same type equated in a WHERE conjunct to the sole key column of a unique index, which the optimizer seeks on, evaluating the UDF once) - per-row execution (also when the statement holds more than 100 scalar UDF references in total, which the engine then never inlines), non-sargable, and (pre-2019, on a database that has switched TSQL\_SCALAR\_UDF\_INLINING off, or on any engine when the UDF proves non-inlineable) forces the whole plan serial (a CLR function forces it only when the function has data access; a CLR function without data access runs per row but leaves the plan parallel). Distinct from a syntactic function-wrapped-column finding on the same predicate: this claim is catalog-proven per-row/serial cost, not sargability loss, and the two are reported independently by design.

A scalar UDF called inside a `WHERE`, `JOIN ... ON`, `HAVING`, or `MERGE ... ON` predicate carries two separate costs, and it's worth keeping them apart. The first is sargability: like any function wrapped around a column, the predicate now evaluates a computed value rather than the column's raw stored bytes, so an index on that column can't be seeked. The second, and the one this rule is specifically catalog-proving, is per-row execution cost: unless the engine can prove the function is safe to inline (T-SQL scalar UDF inlining, available since SQL Server 2019, requires the function body to meet a specific list of conditions - a single RETURN, no side effects, no reference to non-deterministic built-ins, and more), the function executes as its own separately invoked routine once per row the predicate is evaluated against, with its own execution context switch each time. On any version before 2019, or on 2019+ when the function fails an inlining precondition, that per-row invocation additionally forces the entire surrounding query plan serial - SQL Server cannot parallelize a plan that contains a non-inlined scalar UDF call, so a query that would otherwise get a parallel plan on a large table runs single-threaded end to end because of one function call in a predicate. A CLR scalar function is never inlined, but it forces the plan serial only when it has data access; a CLR function without data access still runs per row and leaves the plan parallel.

This is deliberately reported independently from a syntactic function-wrapped-column finding on the same predicate: the two are different claims backed by different evidence. The sargability rule fires from parse-level pattern matching against any function; this rule fires from the engine's own catalog-recorded inlining status for this specific function, and the claim it's making - per-row cost and, conditionally, forced-serial execution - is a distinct, stronger claim that a syntactically-similar but genuinely inlineable function wouldn't earn.

## How can I fix it?

Where the function body is a single expression (`RETURN <expr>` with no branching, temp state, or non-deterministic calls), verify it against SQL Server 2019+'s scalar UDF inlining requirements - if it already qualifies, upgrading the target engine to 2019+ may resolve this without a rewrite. Where it doesn't qualify, or the engine version is fixed below 2019, inline the function's logic directly into the predicate as an ordinary expression, or rewrite it as an inline TVF joined via `CROSS APPLY` so its logic is expanded into the query plan instead of invoked as a separate per-row routine.

### A scalar UDF driving a WHERE predicate

**Noncompliant code example**

```sql
CREATE FUNCTION dbo.discount_price(@price DECIMAL(12,2), @discount DECIMAL(12,2))
RETURNS DECIMAL(12,2)
AS
BEGIN
    DECLARE @result DECIMAL(12,2) = @price;
    WHILE @discount > 0
    BEGIN
        SET @result = @result - 1;
        SET @discount = @discount - 1;
    END;
    RETURN @result;
END;
GO
CREATE TABLE dbo.LineItem
(
    LineItemId    INT           NOT NULL PRIMARY KEY,
    ExtendedPrice DECIMAL(12,2) NOT NULL,
    Discount      DECIMAL(12,2) NOT NULL
);

SELECT LineItemId
FROM dbo.LineItem
WHERE dbo.discount_price(ExtendedPrice, Discount) > 100.00;
```

discount\_price contains a WHILE loop, so the engine cannot inline it: every row's predicate evaluation is a separate routine invocation, and the whole plan is forced serial - on a 10GB TPC-H-scale LineItem table, Microsoft's own measurement of this exact function went from 29 minutes down to 1.6 seconds once it inlined.

**Compliant solution**

```sql
SELECT LineItemId
FROM dbo.LineItem
WHERE ExtendedPrice * (1 - Discount) > 100.00;
```

The expression is inlined directly into the predicate - no per-row function invocation, no forced-serial plan, and the predicate is sargable against ExtendedPrice/Discount directly.

## Verified by an automated test

This exact pattern also has a real, checked-in regression fixture in this tool's own test suite:

`tests/SilentScan.Tests/fixtures/scalar_udf/PREDICATE_fires.sql`

```sql
-- Source: Microsoft Learn, "Scalar UDF Inlining - SQL Server"
-- https://learn.microsoft.com/en-us/sql/relational-databases/user-defined-functions/scalar-udf-inlining
-- The dbo.discount_price function is documented there verbatim (the article's own "single
-- statement scalar UDF" example, measured at 29 minutes vs 1.6 seconds without the UDF on a
-- 10-GB TPC-H database). Placed here in a WHERE clause - the article calls it from a SELECT
-- list instead, but the same per-row/non-sargable cost the article documents applies identically
-- to a predicate use, which is exactly what this fixture's PredicateInvocation kind claims.
CREATE FUNCTION dbo.discount_price
(
    @price DECIMAL (12, 2),
    @discount DECIMAL (12, 2)
)
RETURNS DECIMAL (12, 2)
AS
BEGIN
    RETURN @price * (1 - @discount);
END;
GO
CREATE TABLE dbo.LineItem
(
    LineItemId INT NOT NULL PRIMARY KEY,
    ExtendedPrice DECIMAL(12, 2) NOT NULL,
    Discount DECIMAL(12, 2) NOT NULL
);
GO
SELECT LineItemId
FROM dbo.LineItem
WHERE dbo.discount_price(ExtendedPrice, Discount) > 100.00;
```

`tests/SilentScan.Tests/fixtures/scalar_udf/PREDICATE_clean.sql`

```sql
-- Near-miss for PREDICATE_fires.sql: a built-in function (UPPER) and an unregistered 2-part
-- name in the exact same WHERE position - the "never guess" rule this stream shares with
-- TvfFenceScanner (docs/detection-tasklist.md: "an unresolved call never produces a finding
-- here, rather than guessing either way").
CREATE TABLE dbo.LineItem
(
    LineItemId INT NOT NULL PRIMARY KEY,
    Notes VARCHAR(50) NOT NULL
);
GO
SELECT LineItemId
FROM dbo.LineItem
WHERE UPPER(Notes) = 'X'
  AND dbo.fn_NeverDeclaredAnywhere(LineItemId) = 1;
```

---

Generated by `silentscan rules-doc` from RuleCatalog/RuleDocs - do not hand-edit.
