---
title: "Local Variable Predicate - SilentScan rules"
description: "A predicate compares a column against a DECLARE'd local variable's value, never a formal parameter - the value is invisible to the cardinality estimator, which uses a value-independent estimate instead: the column's average density for an equality, and a fixed guess for inequality, range and LIKE comparisons."
---

[SilentScan](../index.md) / [All rules](../rules.md) / [Predicates &amp; parameters](../rules.md#predicates)

# Local Variable Predicate

`silentscan/predicates/local-variable-predicate`

A medium-confidence or low-confidence finding of this same rule links here too - only the finding's certainty differs, not the underlying issue.

## Why is this an issue?

A predicate compares a column against a DECLARE'd local variable's value, never a formal parameter - the value is invisible to the cardinality estimator, which uses a value-independent estimate instead: the column's average density for an equality, and a fixed guess for inequality, range and LIKE comparisons. The predicate is still fully sargable; only the row-count ESTIMATE is at risk, not the access path. Suppressed when the statement carries OPTION (RECOMPILE). A procedure created WITH RECOMPILE is still reported, since the local variable has no value when the procedure compiles. Fires when predicate on a local variable; OPTION (RECOMPILE) beside OPTIMIZE FOR UNKNOWN, which keeps the density guess; the predicate sits in a procedure created WITH RECOMPILE, which still lacks the statement-level recompile. Never fires when statement with option recompile.

A predicate compared against a DECLARE'd local variable is fully sargable - the column still appears bare, an index on it can still be seeked, and the access path itself is not in question. What's different from comparing against a formal parameter is where the cardinality ESTIMATE comes from. When the optimizer compiles a plan for a predicate against a parameter, it can sniff the actual argument value the caller passed and build a value-specific estimate from the column's statistics histogram - "how many rows actually equal this value." A local variable's value is never visible to the optimizer at compile time: it's assigned by a separate statement (a SET or SELECT) that runs before the predicate, and the optimizer does not execute statements to discover what they'll assign. It has no choice but to use a value-independent estimate, regardless of what the variable will actually hold: for an equality the column's average density - roughly "how many rows share the average distinct value across the whole column" - and for inequality, range and LIKE comparisons a fixed guess.

This is a meaningfully different failure mode from a catch-all OR @p IS NULL predicate: there the plan's overall SHAPE has to compromise across possible values. Here the shape is fine - it'll seek - but the estimated ROW COUNT feeding that seek is generic rather than value-specific. A value-independent estimate can still steer the optimizer wrong further up the plan: a join order chosen because the local-variable predicate was estimated to return a small, average-ish number of rows when the actual value is highly skewed (matching far more or far fewer rows than average), or a memory grant sized for the generic estimate that's too small once the seek returns far more rows than expected, spilling to tempdb.

Suppressed when the statement carries OPTION (RECOMPILE), which defers compilation of that statement until the value the variable holds can be used. A procedure created WITH RECOMPILE is still reported, because it compiles before any local variable has been assigned.

## How can I fix it?

Add OPTION (RECOMPILE) to the statement, so the cardinality estimate for the local-variable predicate is built from the variable's real runtime value instead of a value-independent estimate. Where the variable's value is really just standing in for a caller-supplied value, converting it to a formal parameter of the procedure (so the optimizer can sniff it directly) is often a cleaner fix than reaching for RECOMPILE at all.

### A local variable's value is invisible to estimation

**Noncompliant code example**

```sql
CREATE TABLE dbo.Orders
(
    OrderId    INT NOT NULL PRIMARY KEY,
    CustomerId INT NOT NULL
);
CREATE INDEX IX_Orders_CustomerId ON dbo.Orders(CustomerId);

GO
CREATE PROCEDURE dbo.FindOrdersForTopCustomer
AS
DECLARE @customerId INT = (SELECT TOP (1) CustomerId FROM dbo.Orders GROUP BY CustomerId ORDER BY COUNT(*) DESC);

SELECT OrderId
FROM dbo.Orders
WHERE CustomerId = @customerId;
```

The optimizer compiles the SELECT's plan without knowing what the earlier SET assigns to @customerId, so the seek against IX\_Orders\_CustomerId is real, but its estimated row count comes from the column's average density rather than from how many rows actually belong to the busiest customer - which is likely to be well above average.

**Compliant solution**

```sql
CREATE TABLE dbo.Orders
(
    OrderId    INT NOT NULL PRIMARY KEY,
    CustomerId INT NOT NULL
);
CREATE INDEX IX_Orders_CustomerId ON dbo.Orders(CustomerId);

GO
CREATE PROCEDURE dbo.FindOrdersForTopCustomer
AS
DECLARE @customerId INT = (SELECT TOP (1) CustomerId FROM dbo.Orders GROUP BY CustomerId ORDER BY COUNT(*) DESC);

SELECT OrderId
FROM dbo.Orders
WHERE CustomerId = @customerId
OPTION (RECOMPILE);
```

OPTION (RECOMPILE) defers compilation until @customerId's actual value is known, letting the optimizer build a value-specific estimate from the histogram instead of the value-independent one.

---

Generated by `silentscan rules-doc` from RuleCatalog/RuleDocs - do not hand-edit.
