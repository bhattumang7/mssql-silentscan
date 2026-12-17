---
title: "In Computed Column Or Constraint - SilentScan rules"
description: "A computed column, DEFAULT, or CHECK constraint definition calls a scalar UDF - oracle-confirmed a computed column or CHECK constraint can force serial plans on queries that never name the column (the optimizer consults the constraint), while a DEFAULT forces only INSERT plans serial and leaves SELECT and UPDATE plans parallel; a DEFAULT on a schema-bound, deterministic function that reads no table is evaluated once per statement and is not reported-capable."
---

[SilentScan](../index.md) / [All rules](../rules.md) / [Plan shape &amp; parallelism](../rules.md#plan-shape)

# In Computed Column Or Constraint

`silentscan/scalar-udf/in-computed-column-or-constraint`

A medium-confidence or low-confidence finding of this same rule links here too - only the finding's certainty differs, not the underlying issue.

## Why is this an issue?

A computed column, DEFAULT, or CHECK constraint definition calls a scalar UDF - oracle-confirmed a computed column or CHECK constraint can force serial plans on queries that never name the column (the optimizer consults the constraint), while a DEFAULT forces only INSERT plans serial and leaves SELECT and UPDATE plans parallel; a DEFAULT on a schema-bound, deterministic function that reads no table is evaluated once per statement and is not reported-capable. A CLR function without data access still runs per row but forces no plan on the table serial. Detected from the catalog alone.

A scalar UDF called inside a computed column's definition, a `DEFAULT` constraint, or a `CHECK` constraint is fundamentally different from every other scalar-UDF finding on this page, because it isn't a property of any one query - it's a property of the table itself, baked into the schema. A computed column is (re)evaluated for every row an INSERT, UPDATE, or (for a non-persisted computed column) SELECT touches unless the specific query explicitly excludes it, and a CHECK constraint's function call runs on every INSERT and every UPDATE that could affect the constrained column; both can also make queries that never name the column serial, because the optimizer consults the definition. A DEFAULT is narrower: it fires only on an INSERT that does not supply the column, and oracle-confirmed it forces only that INSERT plan serial - SELECT and UPDATE plans on the same table stay parallel-capable. None of this depends on whether the function is provably inlineable at that engine version. A CLR function without data access is the exception to the serial effect: it still runs per row, but no plan on the table is forced serial because of it.

One exception keeps the DEFAULT case honest: a default that calls a schema-bound, deterministic function that reads no table is evaluated once per statement, not once per row, so the rule does not report it. A default that calls a function that is not schema-bound, reads a table, or depends on the clock is evaluated for every inserted row.

This is also a genuinely different detection stream from the other scalar-UDF rules on this page: those are found by walking a query's predicate, SELECT list, or dependency chain through views and TVFs. This one is found by walking the catalog alone - a computed column's definition, a default constraint's definition, and a check constraint's definition are all recorded as text in `sys.computed_columns`, `sys.default_constraints`, and `sys.check_constraints` respectively - so it fires purely from the schema, independent of whether any scanned query in the corpus ever references the affected table at all. A table can carry this finding on day one, before a single query has been written against it.

## How can I fix it?

For a computed column, replace the function call with the equivalent inline expression in the column's own definition, the same rewrite as any other scalar-UDF-in-expression finding - and if the column is genuinely expensive to recompute per read, consider marking it `PERSISTED` once it no longer depends on a function call, so it's computed once at write time instead of at every read. For a DEFAULT or CHECK constraint, the same principle applies: express the default value or the validation condition as a plain expression in the constraint definition rather than delegating to a function call, so the cost paid on every insert/update is an ordinary expression evaluation rather than a separate routine invocation.

### A computed column defined via a scalar UDF call

**Noncompliant code example**

```sql
CREATE FUNCTION dbo.discount_price(@price DECIMAL(12,2), @discount DECIMAL(12,2))
RETURNS DECIMAL(12,2)
AS
BEGIN
    RETURN @price * (1 - @discount);
END;
GO
CREATE TABLE dbo.LineItem
(
    LineItemId      INT           NOT NULL PRIMARY KEY,
    ExtendedPrice   DECIMAL(12,2) NOT NULL,
    Discount        DECIMAL(12,2) NOT NULL,
    DiscountedPrice AS dbo.discount_price(ExtendedPrice, Discount)
);
```

Every INSERT/UPDATE against LineItem - and, since DiscountedPrice isn't PERSISTED, every SELECT that reads it - re-invokes discount\_price as a separate routine call unless the engine can prove it's inlineable, purely because of how the column is declared.

**Compliant solution**

```sql
CREATE TABLE dbo.LineItem
(
    LineItemId      INT           NOT NULL PRIMARY KEY,
    ExtendedPrice   DECIMAL(12,2) NOT NULL,
    Discount        DECIMAL(12,2) NOT NULL,
    DiscountedPrice AS (ExtendedPrice * (1 - Discount)) PERSISTED
);
```

The computed column expression is inlined directly, so there's no function call at all - and marking it PERSISTED means the value is computed once at write time instead of on every read.

## Verified by an automated test

This exact pattern also has a real, checked-in regression fixture in this tool's own test suite:

`tests/SilentScan.Tests/fixtures/scalar_udf/COMPUTED_COLUMN_fires.sql`

```sql
-- Source: Microsoft Learn, "Scalar UDF Inlining - SQL Server" (dbo.discount_price, the same real,
-- documented function used throughout this fixture set)
-- https://learn.microsoft.com/en-us/sql/relational-databases/user-defined-functions/scalar-udf-inlining
-- A computed column referencing a scalar UDF is itself one of the documented 2019+ inlining
-- blockers ("You don't use the UDF in a computed column or a check constraint definition") -
-- every query touching the table pays the per-row cost, even one that never selects the column.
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
    Discount DECIMAL(12, 2) NOT NULL,
    DiscountedPrice AS dbo.discount_price(ExtendedPrice, Discount)
);
```

`tests/SilentScan.Tests/fixtures/scalar_udf/COMPUTED_COLUMN_clean.sql`

```sql
-- Near-miss for COMPUTED_COLUMN_fires.sql: a computed column with an ordinary arithmetic
-- expression and no scalar UDF call anywhere - must never fire.
CREATE TABLE dbo.LineItem
(
    LineItemId INT NOT NULL PRIMARY KEY,
    ExtendedPrice DECIMAL(12, 2) NOT NULL,
    DoubledPrice AS ExtendedPrice * 2
);
```

`tests/SilentScan.Tests/fixtures/scalar_udf/DEFAULT_CONSTRAINT_fires.sql`

```sql
-- Source: Erik Darling / Darling Data, "SQL Server 2019: What Kind Of Scalar Functions Can't Be
-- Inlined?" (dbo.YearDiff, the same real, cited function used in NOT_INLINEABLE_fires.sql)
-- https://erikdarling.com/sql-server-2019-what-kind-of-functions-cant-be-inlined/
-- A DEFAULT constraint referencing a scalar UDF runs the function on every row-level INSERT that
-- omits the column - real corpus shape (docs/detection-tasklist.md: "37 defaults" in the local
-- production copy reference a UDF).
CREATE OR ALTER FUNCTION dbo.YearDiff(@d DATETIME)
RETURNS INT
WITH SCHEMABINDING,
     RETURNS NULL ON NULL INPUT
AS
BEGIN
DECLARE @YearDiff INT;

SET @YearDiff = DATEDIFF(HOUR, @d, GETDATE())

RETURN @YearDiff
END;
GO
CREATE TABLE dbo.Events
(
    EventId INT NOT NULL PRIMARY KEY,
    OccurredAt DATETIME NOT NULL,
    HoursSinceOccurred INT NOT NULL DEFAULT (dbo.YearDiff(GETDATE()))
);
```

`tests/SilentScan.Tests/fixtures/scalar_udf/DEFAULT_CONSTRAINT_clean.sql`

```sql
-- Near-miss for DEFAULT_CONSTRAINT_fires.sql: a plain constant DEFAULT with no scalar UDF call -
-- must never fire.
CREATE TABLE dbo.Events
(
    EventId INT NOT NULL PRIMARY KEY,
    HoursSinceOccurred INT NOT NULL DEFAULT (0)
);
```

`tests/SilentScan.Tests/fixtures/scalar_udf/CHECK_CONSTRAINT_fires.sql`

```sql
-- Source: SQLShack, "Improvements of Scalar User-defined function performance in SQL Server 2019"
-- (Sales.SalesQuantity, the article's own WideWorldImporters-schema worked example)
-- https://www.sqlshack.com/improvements-of-scalar-user-defined-function-performance-in-sql-server-2019/
-- A CHECK constraint referencing a scalar UDF is documented as its own 2019+ inlining blocker
-- (Microsoft Learn: "You don't use the UDF in a computed column or a check constraint
-- definition") and forces serialized validation on every INSERT/UPDATE to the table.
CREATE FUNCTION Sales.SalesQuantity
    (@Description NVARCHAR(100))
RETURNS SMALLINT
AS
BEGIN
    DECLARE @Count SMALLINT
    SELECT @Count = Quantity
    FROM Sales.OrderLines
    WHERE Description = @Description;
    RETURN(@Count)
END;
GO
CREATE TABLE Sales.OrderLines
(
    OrderLineId INT NOT NULL PRIMARY KEY,
    Description NVARCHAR(100) NOT NULL,
    Quantity SMALLINT NOT NULL,
    CONSTRAINT CK_OrderLines_MinQuantity CHECK (Sales.SalesQuantity(Description) > 0)
);
```

`tests/SilentScan.Tests/fixtures/scalar_udf/CHECK_CONSTRAINT_clean.sql`

```sql
-- Near-miss for CHECK_CONSTRAINT_fires.sql: an ordinary CHECK with no scalar UDF call - must
-- never fire.
CREATE TABLE Sales.OrderLines
(
    OrderLineId INT NOT NULL PRIMARY KEY,
    Quantity SMALLINT NOT NULL,
    CONSTRAINT CK_OrderLines_MinQuantity CHECK (Quantity > 0)
);
```

---

Generated by `silentscan rules-doc` from RuleCatalog/RuleDocs - do not hand-edit.
