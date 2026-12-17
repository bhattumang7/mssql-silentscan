---
title: "Reassigned Parameter - SilentScan rules"
description: "A formal parameter is reassigned (SET/SELECT) on every statically reachable path before a later predicate use of the same name - unlike a plain DECLARE'd local (which was never sniffable at all), the parameter was sniffed."
---

[SilentScan](../index.md) / [All rules](../rules.md) / [Predicates &amp; parameters](../rules.md#predicates)

# Reassigned Parameter

`silentscan/predicates/reassigned-parameter`

A medium-confidence or low-confidence finding of this same rule links here too - only the finding's certainty differs, not the underlying issue.

## Why is this an issue?

A formal parameter is reassigned (SET/SELECT) on every statically reachable path before a later predicate use of the same name - unlike a plain DECLARE'd local (which was never sniffable at all), the parameter was sniffed. When the statement is compiled with the rest of the procedure, its estimate is built from the caller's original argument, not the reassigned value; a statement-level recompile during execution (for example after a statistics change) uses the current value. The predicate is still fully sargable; only the row-count ESTIMATE built from the sniffed value is at risk. Not reported when the database has switched PARAMETER\_SNIFFING off, since no estimate is then built from a sniffed value. Suppressed when the statement carries OPTION (RECOMPILE). A procedure created WITH RECOMPILE is still reported: it compiles every statement from the passed argument before the reassignment runs. Fires when predicate on a reassigned parameter; the predicate sits in a procedure created WITH RECOMPILE, which still lacks the statement-level recompile. Never fires when statement with option recompile.

A formal parameter is normally the one case where the optimizer gets a genuinely value-specific cardinality estimate for free: parameter sniffing means that when a procedure first compiles (or recompiles), the optimizer looks at the actual argument value the caller passed for that call and builds the plan's row-count estimates from the column-statistics histogram at that specific value, rather than falling back to a generic average. This is exactly what a plain DECLARE'd local variable never gets - its value is assigned by a separate statement the optimizer doesn't execute, so it's invisible at compile time no matter what.

A parameter loses that advantage the moment it's reassigned - via SET @p = ... or SELECT @p = ... - on every statically reachable path before a later predicate uses it. The optimizer still sniffs a value for @p, but it's the ORIGINAL value the caller passed in, not the new value the reassignment produced and that the predicate will actually run against by the time it executes. When the statement is compiled with the rest of the procedure, its estimate is built from the caller's original argument, not the reassigned value; a statement-level recompile during execution (for example after a statistics change) uses the current value. An estimate from the original argument reflects a value the predicate never compares against. Mechanically this sits between the other two predicate-estimate findings - the predicate is not using a generic average-density estimate like an untouched local variable would (a value genuinely was sniffed), but that sniffed value is not the one this predicate compares against, which is a distinct and in some ways worse failure than falling back to a generic estimate, because it looks and behaves exactly like ordinary, correct parameter sniffing until the estimate turns out to be wrong.

The predicate itself remains fully sargable - the column still appears bare and any index on it can still be seeked - only the estimated row count built from the now-stale sniffed value is at risk, in the same way it is for a plain local-variable predicate. Suppressed when the statement carries OPTION (RECOMPILE), which defers estimation to execution time, when the reassigned value is known. A procedure created WITH RECOMPILE is still reported, because it compiles every statement from the passed argument before the reassignment runs.

## How can I fix it?

Add OPTION (RECOMPILE) to the statement, so the estimate for the predicate is built from the value @p actually holds at the point the predicate runs, not the compile-time-stale value sniffed from the caller's original argument. Where the reassignment exists only to apply a default when the caller passes NULL, an alternative is restructuring the logic so the predicate compares against the parameter's real, final value through a path the optimizer can still sniff correctly - but RECOMPILE is the direct fix for the estimate itself.

### A parameter reassigned before the predicate that uses it

**Noncompliant code example**

```sql
CREATE TABLE dbo.Orders
(
    OrderId    INT NOT NULL PRIMARY KEY,
    CustomerId INT NOT NULL
);
CREATE INDEX IX_Orders_CustomerId ON dbo.Orders(CustomerId);

GO
CREATE PROCEDURE dbo.FindOrders (@customerId INT)
AS
SET @customerId = @customerId + 0;

SELECT OrderId
FROM dbo.Orders
WHERE CustomerId = @customerId;
```

The optimizer sniffs @customerId's original caller-supplied value to build the estimate, but the predicate actually runs against the value produced by the SET above it - a plan compiled with the procedure carries an estimate for a value the predicate never compares against.

**Compliant solution**

```sql
CREATE TABLE dbo.Orders
(
    OrderId    INT NOT NULL PRIMARY KEY,
    CustomerId INT NOT NULL
);
CREATE INDEX IX_Orders_CustomerId ON dbo.Orders(CustomerId);

GO
CREATE PROCEDURE dbo.FindOrders (@customerId INT)
AS
SET @customerId = @customerId + 0;

SELECT OrderId
FROM dbo.Orders
WHERE CustomerId = @customerId
OPTION (RECOMPILE);
```

OPTION (RECOMPILE) defers estimation until after the SET has run, so the estimate is built from @customerId's actual value at the point the predicate executes.

---

Generated by `silentscan rules-doc` from RuleCatalog/RuleDocs - do not hand-edit.
