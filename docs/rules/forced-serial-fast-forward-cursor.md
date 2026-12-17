---
title: "Fast Forward Cursor - SilentScan rules"
description: "A cursor declared FAST_FORWARD (or the equivalent READ_ONLY without STATIC, KEYSET, DYNAMIC, SCROLL or INSENSITIVE) forces the cursor's own defining query plan serial, confirmed as NonParallelPlanReason=\"NoParallelFastForwardCursor\"."
---

[SilentScan](../index.md) / [All rules](../rules.md) / [Plan shape &amp; parallelism](../rules.md#plan-shape)

# Fast Forward Cursor

`silentscan/forced-serial/fast-forward-cursor`

A medium-confidence or low-confidence finding of this same rule links here too - only the finding's certainty differs, not the underlying issue.

## Why is this an issue?

A cursor declared FAST\_FORWARD (or the equivalent READ\_ONLY without STATIC, KEYSET, DYNAMIC, SCROLL or INSENSITIVE) forces the cursor's own defining query plan serial, confirmed as NonParallelPlanReason="NoParallelFastForwardCursor". A defining query over a system catalog view is not reported, and neither is one that carries OPTION (MAXDOP 1), which already makes that plan serial (MaxDOPSetToOne). This is the opposite of the common 'always use LOCAL FAST\_FORWARD' fetch-overhead advice - that advice is still correct for row-by-row fetch cost, but it is specifically what defeats a parallel plan for the cursor's defining SELECT.

A cursor declared FAST\_FORWARD - or, equivalently, one declared READ\_ONLY (or with FOR READ ONLY) without STATIC, KEYSET, DYNAMIC, SCROLL or INSENSITIVE, which SQL Server also compiles as a fast-forward cursor - asks the engine for a forward-only, read-only cursor optimized for the cheapest possible per-row FETCH. To deliver that guarantee, the engine forces the cursor's own defining SELECT to run with a serial plan; a real executed plan for such a query shows NonParallelPlanReason = "NoParallelFastForwardCursor" on the plan root. The restriction is specifically about being able to fetch rows one at a time, in order, with minimal overhead per fetch - a guarantee a parallel plan's multi-threaded, buffered row production can't provide as cheaply.

This runs directly against the most common cursor-related advice in T-SQL: "if you must use a cursor, always declare it LOCAL FAST\_FORWARD" is correct and remains correct for what it's optimizing - the per-row FETCH cost inside the cursor loop, which FAST\_FORWARD genuinely minimizes better than any other cursor type. What that advice doesn't cover is the defining SELECT itself: the query that determines what the cursor's rows are in the first place. That query pays the FAST\_FORWARD tax up front, once, as a forced-serial compile and execution, before the first row is ever fetched. FAST\_FORWARD makes the cursor's row-by-row loop cheap; it does not make the cursor's underlying query cheap, and can make that underlying query's own execution slower than the same query run as a plain SELECT with a parallel plan available.

This tension is invisible in the DECLARE CURSOR statement itself - nothing about the syntax signals which of the two costs is going to dominate for a given query. A cursor over a small, cheap lookup pays a negligible serial-plan cost either way; a cursor whose defining SELECT does a large scan, join, or aggregation is where the forced-serial restriction on that one query can genuinely matter.

A cursor whose defining query carries OPTION (MAXDOP 1) is serial because of that hint - a real executed plan reports NonParallelPlanReason = "MaxDOPSetToOne" for the defining query - so changing the cursor type would not change that plan, and the finding is not reported for it. OPTION (MAXDOP 0) or any other degree does not change the reason, and the finding stays.

## How can I fix it?

There's no cursor-type substitution that resolves this - forcing the defining query serial is inherent to what FAST\_FORWARD is. If the cursor's defining SELECT is itself expensive enough that its own parallelism loss is a measured problem, the real fix is almost always to avoid the cursor altogether and rewrite the row-by-row logic as a set-based statement (a single UPDATE/INSERT joined to the source set, a windowed query, or a MERGE), which removes both the cursor's per-row FETCH overhead and the defining query's forced-serial restriction at once. Switching to a different cursor type only trades one cost for another - it does not remove the forced-serial restriction from a FAST\_FORWARD-shaped declaration, since the restriction follows from the read-only forward-only guarantee itself.

### A FAST\_FORWARD cursor's defining query loses parallelism

**Noncompliant code example**

```sql
CREATE TABLE dbo.Orders
(
    OrderId    INT           NOT NULL PRIMARY KEY,
    CustomerId INT           NOT NULL,
    Total      DECIMAL(10,2) NOT NULL,
    Region     VARCHAR(20)   NOT NULL
);

DECLARE @OrderId INT, @Total DECIMAL(10,2);

DECLARE order_cursor CURSOR LOCAL FAST_FORWARD FOR
    SELECT OrderId, Total
    FROM dbo.Orders
    WHERE Region = 'EMEA';

OPEN order_cursor;
FETCH NEXT FROM order_cursor INTO @OrderId, @Total;

WHILE @@FETCH_STATUS = 0
BEGIN
    -- per-row processing
    FETCH NEXT FROM order_cursor INTO @OrderId, @Total;
END;

CLOSE order_cursor;
DEALLOCATE order_cursor;
```

The SELECT ... WHERE Region = 'EMEA' defining this cursor is forced onto a serial plan by the FAST\_FORWARD declaration - on a large dbo.Orders table this defining scan can be slower than the same SELECT run standalone with a parallel plan available, independent of how cheap the row-by-row FETCH loop itself is.

**Compliant solution**

```sql
UPDATE o
SET o.Total = o.Total -- per-row logic expressed set-based
FROM dbo.Orders AS o
WHERE o.Region = 'EMEA';
```

Rewriting the row-by-row loop as a single set-based statement removes the cursor - and with it both the per-row FETCH overhead and the forced-serial restriction on the underlying query - letting the optimizer parallelize the whole operation if it judges that worthwhile.

---

Generated by `silentscan rules-doc` from RuleCatalog/RuleDocs - do not hand-edit.
