---
title: "Table Variable Stale Estimate In Loop - SilentScan rules"
description: "A table variable is read as a query source inside a WHILE loop that also writes to it - oracle-confirmed the cardinality estimate freezes at the row count from the first iteration that executed the read and never re-adjusts as the loop keeps growing the table variable."
---

[SilentScan](../index.md) / [All rules](../rules.md) / [Query anti-patterns](../rules.md#query-patterns)

# Table Variable Stale Estimate In Loop

`silentscan/query/table-variable-stale-estimate-in-loop`

A medium-confidence or low-confidence finding of this same rule links here too - only the finding's certainty differs, not the underlying issue.

## Why is this an issue?

A table variable is read as a query source inside a WHILE loop that also writes to it - oracle-confirmed the cardinality estimate freezes at the row count from the first iteration that executed the read and never re-adjusts as the loop keeps growing the table variable. A read statement that carries OPTION (RECOMPILE), or that also reads a temporary table the loop modifies, is not reported: oracle-confirmed its estimate follows the growth. Fires when table variable read in a growing loop; table variable read together with a table the loop does not modify. Never fires when statement with option recompile.

A single statement that reads a table variable is compiled once and its plan is typically reused for the lifetime of that compiled batch - table variables don't trigger the automatic recompilation that a #temp table's statistics changes do, because (below deferred compilation) they carry no statistics to become stale in the first place, and even with deferred compilation the deferral only applies to the very first compile. Inside a WHILE loop that both writes to a table variable and reads from it on every iteration, this becomes a moving target: the read statement is compiled once, against whatever the table variable looked like the first time that statement executed, and every later iteration reuses that same plan and the same cardinality estimate even as the table variable keeps growing.

This scan's oracle confirms the freeze directly against plan XML rather than assuming it from the loop shape: the estimated row count recorded for the read operator stays pinned to the size the table variable had at (or near) the first iteration, while the actual row count climbs with each pass through the loop. A loop that inserts one row per iteration and reads the accumulated table variable back on iteration 500 is still compiled against something close to a 1-row (or single-iteration) estimate, so the optimizer keeps choosing a plan shaped for a handful of rows - typically nested loops - long after the table variable holds enough rows that a different plan would be faster.

The practical effect is a query that gets progressively slower relative to its own estimate as the loop runs, without ever triggering a recompile to correct it, because nothing about a table variable's growth is a statistics-invalidation event the way it is for a permanent or temp table.

A read statement that carries OPTION (RECOMPILE) is not reported: oracle-confirmed that such a statement is recompiled on every iteration and its estimate follows the growing table variable, while the same loop without the hint keeps the first iteration's estimate. The same applies to a read that also uses a temporary table the loop modifies, because the temporary table's changes recompile the statement.

## How can I fix it?

A read statement carrying OPTION (RECOMPILE) is recompiled on every iteration and gets an estimate matching the current row count, so it is not reported.

Replace the table variable with a #temp table for any loop that both grows it and reads it back for a cost-sensitive operation: #temp tables carry real statistics, and SQL Server automatically recompiles a statement once the underlying temp table's row count has changed enough to invalidate the cached plan, so later iterations get a fresh estimate instead of reusing the first iteration's guess. Where switching object types isn't practical, forcing a recompile of the read statement on each iteration (for example with `OPTION (RECOMPILE)`) achieves the same effect at the cost of repeated compilation overhead every pass through the loop.

### A table variable grown and read inside the same loop

**Noncompliant code example**

```sql
CREATE TABLE dbo.SourceRows (RowId INT NOT NULL PRIMARY KEY, Amount DECIMAL(10,2) NOT NULL);
CREATE TABLE dbo.Batches (BatchTotal DECIMAL(18,2) NOT NULL);

DECLARE @Accumulator TABLE (RowId INT NOT NULL, Amount DECIMAL(10,2) NOT NULL);
DECLARE @NextRowId INT = 1;

WHILE @NextRowId <= 1000
BEGIN
    INSERT INTO @Accumulator (RowId, Amount)
    SELECT RowId, Amount FROM dbo.SourceRows WHERE RowId = @NextRowId;

    INSERT INTO dbo.Batches (BatchTotal)
    SELECT SUM(Amount) FROM @Accumulator;

    SET @NextRowId += 1;
END;
```

The SELECT SUM(Amount) FROM @Accumulator statement is compiled once, against @Accumulator's size at the first iteration - by iteration 1000 the table variable holds 1000 rows but the cached plan is still estimating for the handful of rows present when it first compiled.

**Compliant solution**

```sql
CREATE TABLE #Accumulator (RowId INT NOT NULL, Amount DECIMAL(10,2) NOT NULL);
DECLARE @NextRowId INT = 1;

WHILE @NextRowId <= 1000
BEGIN
    INSERT INTO #Accumulator (RowId, Amount)
    SELECT RowId, Amount FROM dbo.SourceRows WHERE RowId = @NextRowId;

    INSERT INTO dbo.Batches (BatchTotal)
    SELECT SUM(Amount) FROM #Accumulator;

    SET @NextRowId += 1;
END;
```

\#Accumulator's statistics update as it grows, and SQL Server recompiles the SELECT SUM(...) statement once that growth crosses the recompilation threshold, so later iterations get an estimate that reflects the temp table's actual current size.

---

Generated by `silentscan rules-doc` from RuleCatalog/RuleDocs - do not hand-edit.
