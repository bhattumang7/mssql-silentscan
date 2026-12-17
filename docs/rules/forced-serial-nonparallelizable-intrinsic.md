---
title: "Nonparallelizable Intrinsic - SilentScan rules"
description: "One of a finite, oracle-confirmed list of intrinsic functions/globals (for example OBJECT_ID, IDENT_CURRENT, ENCRYPTBYKEY, the ERROR_* functions and @@TRANCOUNT, and SESSION_CONTEXT below compatibility level 150) referenced inside a query with a real FROM clause forces that query's plan serial, confirmed as NonParallelPlanReason=\"NonParallelizableIntrinsicFunction\"."
---

[SilentScan](../index.md) / [All rules](../rules.md) / [Plan shape &amp; parallelism](../rules.md#plan-shape)

# Nonparallelizable Intrinsic

`silentscan/forced-serial/nonparallelizable-intrinsic`

A medium-confidence or low-confidence finding of this same rule links here too - only the finding's certainty differs, not the underlying issue.

## Why is this an issue?

One of a finite, oracle-confirmed list of intrinsic functions/globals (for example OBJECT\_ID, IDENT\_CURRENT, ENCRYPTBYKEY, the ERROR\_\* functions and @@TRANCOUNT, and SESSION\_CONTEXT below compatibility level 150) referenced inside a query with a real FROM clause forces that query's plan serial, confirmed as NonParallelPlanReason="NonParallelizableIntrinsicFunction". A query over a system catalog view is already serial and is not reported, and neither is a query in a statement that carries OPTION (MAXDOP 1), which already makes that plan serial (MaxDOPSetToOne).

A small, oracle-confirmed set of built-in functions and globals - OBJECT\_ID, IDENT\_CURRENT, ERROR\_NUMBER, ERROR\_MESSAGE, ERROR\_LINE, ERROR\_SEVERITY, ERROR\_STATE, ERROR\_PROCEDURE, and @@TRANCOUNT - read state that is scoped to the current session or the current transaction: the active error context of a TRY/CATCH block, the current transaction nesting depth, or metadata lookups whose result can depend on session-level settings. That state isn't something the engine can hand out consistently to several parallel worker threads evaluating the same query at once - each thread would need a coherent, identical view of session/transaction-scoped state that was never designed to be read concurrently from multiple execution contexts within one statement.

Rather than risk a race or an inconsistent read across worker threads, SQL Server simply forces serial execution for any query that references one of these functions from within a real FROM clause - a query actually touching a table or view, not just a bare SELECT ERROR\_MESSAGE() with no FROM. A real executed plan for such a query shows NonParallelPlanReason = "NonParallelizableIntrinsicFunction" on the plan root, confirming the specific mechanism rather than leaving it to guesswork from the plan shape alone.

This most often shows up unintentionally inside a CATCH block that logs error details by joining a diagnostics table against something computed from ERROR\_MESSAGE()/ ERROR\_NUMBER(), or in a query that calls OBJECT\_ID() or IDENT\_CURRENT() per row (e.g. in a computed column expression or a correlated subquery) rather than once up front. In both cases the author's intent was almost always just "read this one session-scoped value," not "make the engine evaluate it fresh once per parallel worker" - the forced-serial behavior is a side effect of where the call sits in the query, not of anything the author was trying to achieve.

SESSION\_CONTEXT is in the list only below compatibility level 150: on SQL Server 2022 and 2025 a query reading it is serial at levels 110 to 140 and goes parallel from 150 on, so the finding is reported only when the database level (or a USE HINT QUERY\_OPTIMIZER\_COMPATIBILITY\_LEVEL\_n on the statement) is below 150.

A statement that already carries OPTION (MAXDOP 1) is serial because of that hint - a real executed plan reports NonParallelPlanReason = "MaxDOPSetToOne" for it, not the intrinsic - so moving the call into a variable would not change its plan, and the finding is not reported for it. OPTION (MAXDOP 0) or any other degree does not change the reason, and the finding stays.

## How can I fix it?

Compute the intrinsic's value into a variable before the query runs, then reference the variable inside the query instead of calling the function directly. This changes nothing about the value the query sees - it's evaluated once, at the same point in execution, either way - but removes the function call from the query's own execution plan, so the NonParallelizableIntrinsicFunction restriction no longer applies to that query and the optimizer is free to consider a parallel plan for it.

### ERROR\_MESSAGE() referenced inside a query forces it serial

**Noncompliant code example**

```sql
CREATE TABLE dbo.ErrorLog
(
    LogId     INT IDENTITY PRIMARY KEY,
    OrderId   INT           NOT NULL,
    ErrorText VARCHAR(4000) NOT NULL
);

CREATE TABLE dbo.PendingOrders
(
    OrderId INT NOT NULL PRIMARY KEY,
    Total   DECIMAL(10,2) NOT NULL
);

BEGIN TRY
    UPDATE dbo.PendingOrders SET Total = Total / 0;
END TRY
BEGIN CATCH
    INSERT INTO dbo.ErrorLog (OrderId, ErrorText)
    SELECT OrderId, ERROR_MESSAGE()
    FROM dbo.PendingOrders;
END CATCH;
```

ERROR\_MESSAGE() is called once per row inside the SELECT's FROM-clause query over dbo.PendingOrders, forcing that query onto a serial plan even though it would otherwise be a plain scan eligible for parallelism.

**Compliant solution**

```sql
BEGIN TRY
    UPDATE dbo.PendingOrders SET Total = Total / 0;
END TRY
BEGIN CATCH
    DECLARE @ErrorText VARCHAR(4000) = ERROR_MESSAGE();

    INSERT INTO dbo.ErrorLog (OrderId, ErrorText)
    SELECT OrderId, @ErrorText
    FROM dbo.PendingOrders;
END CATCH;
```

ERROR\_MESSAGE() is evaluated once into @ErrorText before the query runs; the query itself now only references a plain variable, so it's no longer subject to the NonParallelizableIntrinsicFunction restriction.

---

Generated by `silentscan rules-doc` from RuleCatalog/RuleDocs - do not hand-edit.
