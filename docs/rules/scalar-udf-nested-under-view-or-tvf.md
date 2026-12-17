---
title: "Nested Under View Or TVF - SilentScan rules"
description: "A view or inline TVF referenced here calls a scalar UDF, transitively, somewhere in its own definition - the per-row cost (and, pre-2019, forced-serial plan) is inherited invisibly through however many layers sit between, and where the engine does not inline the function the forced-serial plan applies even to a query that never selects the column the function computes."
---

[SilentScan](../index.md) / [All rules](../rules.md) / [Plan shape &amp; parallelism](../rules.md#plan-shape)

# Nested Under View Or TVF

`silentscan/scalar-udf/nested-under-view-or-tvf`

A medium-confidence or low-confidence finding of this same rule links here too - only the finding's certainty differs, not the underlying issue.

## Why is this an issue?

A view or inline TVF referenced here calls a scalar UDF, transitively, somewhere in its own definition - the per-row cost (and, pre-2019, forced-serial plan) is inherited invisibly through however many layers sit between, and where the engine does not inline the function the forced-serial plan applies even to a query that never selects the column the function computes. Not reported for a function the engine inlines. A CLR function forces the plan serial only when it has data access. Pre-2019 an inline TVF's expansion spreads the UDF into every caller; 2019+ a scalar-UDF call inside an iTVF is itself a FROID inlining-blocker interaction.

This is reported only for a function the engine does not inline.

A view or inline TVF is transparent to the optimizer - referencing one expands its defining query into the caller before optimization, exactly as if the caller had written that query out by hand. That means if the view's own SELECT list, or an inline TVF it in turn depends on, calls a scalar UDF anywhere in the chain, the per-row execution cost - and, when the function isn't provably inlineable, the forced-serial plan - is inherited by every query that touches the view, regardless of how many layers of views sit between the final caller and the function call. A CLR function without data access inherits only the per-row cost, not a serial plan.

This is easy to miss for the same reason the TVF-fence nesting case is: the query that finally pays the cost reads `SELECT ... FROM dbo.vw_LineItemPricing WHERE DiscountedPrice > 100.00`, with no function name anywhere in sight and nothing in the WHERE clause that looks unusual. The scalar UDF call is sitting inside the view's own SELECT list, computing DiscountedPrice as a derived column - so from the caller's side this looks like an ordinary column comparison, and only tracing the view's definition (and recursively, anything it in turn selects from) reveals the per-row function call actually driving the cost.

## How can I fix it?

Trace the view or inline TVF down to wherever it calls the scalar UDF, and apply the same fix that would apply to a direct call: if the function body is a single expression that qualifies for SQL Server 2019+ inlining, upgrading the target engine may resolve this without any rewrite. Otherwise, inline the function's expression directly into the view's own SELECT list in place of the function call, so nothing in the chain requires a separate per-row invocation.

### A view computes a column via a scalar UDF, invisibly to the caller

**Noncompliant code example**

```sql
ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 140;
GO
CREATE FUNCTION dbo.discount_price(@price DECIMAL(12,2), @discount DECIMAL(12,2))
RETURNS DECIMAL(12,2)
AS
BEGIN
    RETURN @price * (1 - @discount);
END;
GO
CREATE TABLE dbo.LineItem
(
    LineItemId    INT           NOT NULL PRIMARY KEY,
    ExtendedPrice DECIMAL(12,2) NOT NULL,
    Discount      DECIMAL(12,2) NOT NULL
);
GO
CREATE VIEW dbo.vw_LineItemPricing AS
SELECT LineItemId, dbo.discount_price(ExtendedPrice, Discount) AS DiscountedPrice
FROM dbo.LineItem;
GO
SELECT LineItemId
FROM dbo.vw_LineItemPricing
WHERE DiscountedPrice > 100.00;
```

Nothing in the final query names discount\_price, but vw\_LineItemPricing's SELECT list does - the view's expansion carries the same per-row invocation cost (and, if not inlined, forced-serial plan) as calling the function directly in the WHERE clause.

**Compliant solution**

```sql
CREATE TABLE dbo.LineItem
(
    LineItemId    INT           NOT NULL PRIMARY KEY,
    ExtendedPrice DECIMAL(12,2) NOT NULL,
    Discount      DECIMAL(12,2) NOT NULL
);
GO
CREATE VIEW dbo.vw_LineItemPricing AS
SELECT LineItemId, ExtendedPrice * (1 - Discount) AS DiscountedPrice
FROM dbo.LineItem;
```

The expression is inlined directly into the view's SELECT list - no function call anywhere in the chain, so every caller of the view gets an ordinary computed expression instead of a per-row routine invocation.

## Verified by an automated test

This exact pattern also has a real, checked-in regression fixture in this tool's own test suite:

`tests/SilentScan.Tests/fixtures/scalar_udf/NESTED_UNDER_VIEW_OR_TVF_fires.sql`

```sql
-- Source: Microsoft Learn, "Scalar UDF Inlining - SQL Server" (dbo.discount_price, the same
-- real, documented function used in PREDICATE_fires.sql)
-- https://learn.microsoft.com/en-us/sql/relational-databases/user-defined-functions/scalar-udf-inlining
-- Reproduces the "permissions function wrapped in a view" shape this stream shares with the
-- MSTVF-as-fence stream: a view that looks like an ordinary object at its own call sites secretly
-- calls a scalar UDF in its SELECT list, so every consumer of the view inherits the per-row cost
-- invisibly. The call site below (FROM dbo.vw_LineItemPricing) names something that reads exactly
-- like a harmless view.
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
CREATE VIEW dbo.vw_LineItemPricing
AS
SELECT LineItemId, dbo.discount_price(ExtendedPrice, Discount) AS DiscountedPrice
FROM dbo.LineItem;
GO

SELECT LineItemId
FROM dbo.vw_LineItemPricing
WHERE DiscountedPrice > 100.00;
```

`tests/SilentScan.Tests/fixtures/scalar_udf/NESTED_UNDER_VIEW_OR_TVF_clean.sql`

```sql
-- Near-miss for NESTED_UNDER_VIEW_OR_TVF_fires.sql: an ordinary view over a base table, with no
-- scalar UDF anywhere in its own definition - must never fire.
CREATE TABLE dbo.LineItem
(
    LineItemId INT NOT NULL PRIMARY KEY,
    ExtendedPrice DECIMAL(12, 2) NOT NULL
);
GO
CREATE VIEW dbo.vw_LineItemPlain
AS
SELECT LineItemId, ExtendedPrice
FROM dbo.LineItem;
GO

SELECT LineItemId
FROM dbo.vw_LineItemPlain
WHERE ExtendedPrice > 100.00;
```

---

Generated by `silentscan rules-doc` from RuleCatalog/RuleDocs - do not hand-edit.
