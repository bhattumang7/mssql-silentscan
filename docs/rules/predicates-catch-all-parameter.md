---
title: "Catch All Parameter - SilentScan rules"
description: "A predicate of the shape (Col = @p OR @p IS NULL) - the 'catch-all'/'kitchen-sink' optional-filter idiom."
---

[SilentScan](../index.md) / [All rules](../rules.md) / [Predicates &amp; parameters](../rules.md#predicates)

# Catch All Parameter

`silentscan/predicates/catch-all-parameter`

A medium-confidence or low-confidence finding of this same rule links here too - only the finding's certainty differs, not the underlying issue.

## Why is this an issue?

A predicate of the shape (Col = @p OR @p IS NULL) - the 'catch-all'/'kitchen-sink' optional-filter idiom. One cached plan must stay correct for every possible NULL/non-NULL state of @p, which typically forces a scan regardless of what value is actually passed. Not reported for a column that leads no index, which scans either way. Suppressed when the same conjunction also pins the column to the filter's literal, or the statement carries OPTION (RECOMPILE), which lets the optimizer see the real value on each call. A procedure created WITH RECOMPILE is still reported: it compiles against the passed value but cannot embed it, so the one-branch-fits-all shape stays. Also suppressed, when the query has only one such optional parameter, at database compatibility level 170 or later unless the database has switched OPTIONAL\_PARAMETER\_OPTIMIZATION off, where the engine compiles a plan per branch for this shape in a SELECT, UPDATE, DELETE or INSERT ... SELECT, but not in a variable-assigning SELECT, a SET or DECLARE subquery, an IF predicate, a cursor declaration or an insert into a table variable. Fires when catch all optional filter; the predicate sits in a procedure created WITH RECOMPILE, which still lacks the statement-level recompile. Never fires when statement with option recompile.

The shape (Column = @p OR @p IS NULL) is one of the most common idioms in hand-written search procedures, because it reads as exactly what the author wants: "if the caller supplied a filter value, apply it; otherwise return every row." It's a natural way to build one procedure that serves both a filtered and an unfiltered search without branching into separate statements. The problem is that SQL Server compiles and caches one execution plan for the statement, and that single plan has to remain correct no matter which branch actually applies at runtime - the optimizer can't compile a different plan for the "@p is NULL, return everything" case versus the "@p has a value, filter tightly" case, because it only gets to choose a plan once, at compile time, before it knows what any future caller will pass.

Because one plan must stay correct across both possibilities, the optimizer is forced toward a plan that works acceptably (never optimally) for both extremes at once, which in practice usually means a full scan regardless of what value is actually supplied on a given call - even a call that provides a highly selective value gets the same scan a NULL call would need. This is made worse by parameter sniffing: whichever value @p happens to hold on the very first call that compiles the plan gets baked in, and every subsequent call - regardless of its own @p value - reuses that same cached plan until it's evicted or the statement is recompiled.

This finding is only reported for a column that leads an index, since that is the seek the idiom forfeits; a column that leads no index scans either way, with or without OPTION (RECOMPILE), so there is nothing to lose.

This finding is suppressed when the statement carries OPTION (RECOMPILE), because that compiles a fresh plan with the current value of @p embedded on every execution, at which point the optimizer can choose a seek when a value is supplied and a scan when it is not. A procedure created WITH RECOMPILE is still reported: it compiles against the passed value but cannot embed it, so the plan keeps the shape that covers both branches.

It is also suppressed in a database at compatibility level 170 or higher: oracle-confirmed on SQL Server 2025, optional parameter optimization there compiles a plan per branch for this exact shape in a SELECT, UPDATE, DELETE or INSERT ... SELECT, so a selective call seeks the index and reads a small fraction of the pages the full scan reads at level 160 or lower. A variable-assigning SELECT, a subquery in SET or DECLARE, an IF predicate, a cursor declaration and an insert into a table variable get no such plan and are still reported. A local variable never qualifies. The optimization is also switched off by the database scoped configuration OPTIONAL\_PARAMETER\_OPTIMIZATION = OFF, in which case a database at level 170 is reported like one at level 160.

The suppression applies only to a query with one optional parameter. With two or more, which filters get a plan per branch depends on the first compilation, and a call that filters on another one still scans, so each is reported.

## How can I fix it?

Add OPTION (RECOMPILE) to the statement, so the optimizer builds a plan against the actual runtime value of @p on every call instead of one plan that has to stay valid for every possible NULL/non-NULL state at once. This trades a small per-execution compilation cost for a plan shaped correctly to each call - usually a clear win for a procedure that's called with a real filter value far more often than with NULL. If recompiling every call is too costly for a very hot procedure, the alternative is splitting the optional-filter logic into separate statements (an IF branch per filter combination, or dynamic SQL built per call) so each gets its own plan, but that's a larger rewrite than adding RECOMPILE.

### An optional-filter search procedure with one cached plan

**Noncompliant code example**

```sql
CREATE TABLE dbo.Orders
(
    OrderId    INT NOT NULL PRIMARY KEY,
    CustomerId INT NOT NULL
);
CREATE INDEX IX_Orders_CustomerId ON dbo.Orders(CustomerId);

GO
CREATE PROCEDURE dbo.FindOrders (@customerId INT = NULL)
AS
SELECT OrderId
FROM dbo.Orders
WHERE CustomerId = @customerId OR @customerId IS NULL;
```

One plan is compiled and cached from whichever @customerId value first triggers compilation, then reused for every later call regardless of whether that call passes a selective CustomerId or NULL - the plan can't adapt per call.

**Compliant solution**

```sql
CREATE PROCEDURE dbo.FindOrders (@customerId INT = NULL)
AS
SELECT OrderId
FROM dbo.Orders
WHERE CustomerId = @customerId OR @customerId IS NULL
OPTION (RECOMPILE);
```

OPTION (RECOMPILE) forces a fresh plan on every execution, built against that call's actual @customerId value - a seek when a real value is passed, a scan only when it's genuinely NULL.

---

Generated by `silentscan rules-doc` from RuleCatalog/RuleDocs - do not hand-edit.
