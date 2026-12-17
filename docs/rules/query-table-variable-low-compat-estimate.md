---
title: "Table Variable Low Compat Estimate - SilentScan rules"
description: "A table variable is used as a query source while the connected database's compatibility level is below 150, or the database has switched DEFERRED_COMPILATION_TV off at any level - oracle-confirmed the optimizer's cardinality estimate is fixed at exactly 1 row regardless of how many rows were actually loaded, below that level."
---

[SilentScan](../index.md) / [All rules](../rules.md) / [Query anti-patterns](../rules.md#query-patterns)

# Table Variable Low Compat Estimate

`silentscan/query/table-variable-low-compat-estimate`

A medium-confidence or low-confidence finding of this same rule links here too - only the finding's certainty differs, not the underlying issue.

## Why is this an issue?

A table variable is used as a query source while the connected database's compatibility level is below 150, or the database has switched DEFERRED\_COMPILATION\_TV off at any level - oracle-confirmed the optimizer's cardinality estimate is fixed at exactly 1 row regardless of how many rows were actually loaded, below that level. A statement carrying USE HINT('FORCE\_DEFERRED\_COMPILATION\_TV') gets the real row count below that level too, unless it also carries DISABLE\_DEFERRED\_COMPILATION\_TV or the database has switched DEFERRED\_COMPILATION\_TV off. A statement that also reads a temporary table created in the same module or batch is not reported: it is compiled when it runs and sees the real row count. A table variable read in a statement that also reads a table-valued parameter keeps the fixed 1-row estimate at any compatibility level, oracle-confirmed: the table-valued parameter itself gets its real row count. Exception, also oracle-confirmed: a session running under DBCC TRACEON(11034) gets a real cardinality estimate instead, at any compatibility level - a session trace flag isn't visible to static analysis, so this rule can false-positive under it. Fires when table variable joined below compat 150; table variable read in a statement that also reads a table-valued parameter, at any compatibility level. Never fires when statement with option recompile; the table-valued parameter is read by a different statement than the one that reads the table variable, so the table variable statement still gets deferred compilation; the statement also reads a temporary table created in the same module or batch, so it is compiled when it runs and sees the real row count; the statement carries USE HINT('FORCE\_DEFERRED\_COMPILATION\_TV') and nothing switches deferred compilation off.

A table variable is declared with DECLARE @t TABLE(...), not SELECT/INSERT INTO a #temp table, and that difference is more than syntax: below database compatibility level 150, SQL Server never maintains column-level statistics for a table variable at all. When the optimizer compiles a query that reads from the table variable, it has no histogram, no density information, nothing to estimate a row count from - so it falls back to a fixed guess of exactly 1 row, regardless of whether the table variable was just loaded with 10 rows or 10 million. This scan verifies the fixed-1-row estimate against the actual plan XML rather than assuming it from the DECLARE alone, because the behavior is compatibility-level-gated, not table-variable-gated in an absolute sense.

A statement that also reads a temporary table created in the same module or batch is compiled when it runs, sees the real row count, and is not reported.

The 1-row estimate cascades into every operator downstream of it. A join against the table variable gets sized for a 1-row build side and the optimizer picks a nested loops join - fine at genuinely small row counts, catastrophic once the table variable holds thousands of rows and the loop runs once per outer row. Memory grants for spills and sorts are sized off the same 1-row guess, so a sort that needs gigabytes gets a grant for kilobytes and spills to tempdb. None of this shows up in the source text; the query looks identical whether it runs against 1 row or 1 million, and only the execution plan reveals the fixed estimate.

SQL Server 2019 (compatibility level 150) introduced table variable deferred compilation specifically to close this gap: the statement that first reads a table variable is compiled after the variable has actually been populated, so the optimizer gets a real row count for that read, the same way it already did for #temp tables. This finding only fires below that compatibility level, where deferred compilation isn't available and the fixed-1-row estimate is unavoidable for any table variable read, or where the database has switched the DEFERRED\_COMPILATION\_TV database scoped configuration off, which brings the fixed estimate back at any level.

A statement carrying `USE HINT('FORCE_DEFERRED_COMPILATION_TV')` gets deferred compilation below level 150 as well, so it is not reported, unless the same statement also carries `DISABLE_DEFERRED_COMPILATION_TV` or the database has switched the DEFERRED\_COMPILATION\_TV configuration off: either of those wins over the force hint.

A statement that reads a table-valued parameter along with a table variable declared in the module gets no deferred compilation at any level: the table variable stays at the fixed 1-row estimate while the table-valued parameter itself is estimated from its real rows. A table-valued parameter read by a separate statement does not affect the table variable's statement.

The level that decides is the one the statement compiles under: a USE HINT('QUERY\_OPTIMIZER\_COMPATIBILITY\_LEVEL\_n') on the statement replaces the database level in both directions.

It fires only where the estimate can change the plan: a table variable joined to another row source, or read under GROUP BY, DISTINCT, or an IN / EXISTS semi-join. A table variable that is the only row source of a plain select, an ORDER BY, TOP, COUNT or SUM, an INSERT ... SELECT, or a filter gets the same plan whatever row count the optimizer assumes, so those reads are not flagged.

One documented exception: a session running under DBCC TRACEON(11034) gets a real cardinality estimate for a table variable read at any compatibility level, oracle- confirmed (compat level 140, 5,000-row table variable: EstimateRows goes from 1 without the trace flag to 5000 with it, session-scoped). A session trace flag isn't visible to static analysis, so this rule can false-positive for a query that only ever runs under that trace flag - a narrow, deliberate exception rather than something typical code relies on.

## How can I fix it?

Where raising the database's compatibility level to 150 or higher is possible, that alone fixes this for every table variable in the database - deferred compilation kicks in automatically, no code changes required. Where the compatibility level is pinned below 150 for another reason (an application dependency on older cardinality estimator behavior, for instance), replace the table variable with a #temp table for any query path where the row count materially affects the plan: #temp tables get real column statistics and an accurate cardinality estimate at every compatibility level, at the cost of the transactional/scoping differences between the two object types.

### A table variable loaded with thousands of rows, estimated at 1

**Noncompliant code example**

```sql
ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 140;

CREATE TABLE dbo.Orders
(
    OrderId    INT      NOT NULL PRIMARY KEY,
    CustomerId INT      NOT NULL,
    OrderDate  DATETIME NOT NULL
);

DECLARE @RecentOrders TABLE (OrderId INT NOT NULL PRIMARY KEY);

INSERT INTO @RecentOrders (OrderId)
SELECT OrderId
FROM dbo.Orders
WHERE OrderDate >= DATEADD(DAY, -30, GETDATE());

SELECT o.OrderId, o.CustomerId
FROM dbo.Orders AS o
JOIN @RecentOrders AS r ON r.OrderId = o.OrderId;
```

At compatibility level 140, the optimizer compiles the join against @RecentOrders assuming it holds exactly 1 row, no matter how many rows the preceding INSERT actually loaded - the plan XML shows an EstimatedRows of 1 on that side even when thousands of rows are present, and a nested loops join gets picked that would be wrong at real volume.

**Compliant solution**

```sql
ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 150;

-- Same batch as above, now compiled with table variable deferred compilation.
```

At compatibility level 150+, the statement reading @RecentOrders is deferred-compiled after the INSERT has populated it, so the optimizer estimates the real row count instead of a fixed 1.

---

Generated by `silentscan rules-doc` from RuleCatalog/RuleDocs - do not hand-edit.
