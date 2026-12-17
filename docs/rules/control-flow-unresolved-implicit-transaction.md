---
title: "Unresolved Implicit Transaction - SilentScan rules"
description: "SET IMPLICIT_TRANSACTIONS ON, or SET ANSI_DEFAULTS ON (which switches the same session setting on, and SET ANSI_DEFAULTS OFF switches it off), is in effect (set earlier in the same module body, the last SET before the statement deciding) when an INSERT/UPDATE/DELETE/MERGE/TRUNCATE TABLE/a SELECT, DECLARE initializer or SET assignment that reads a table, view or table variable anywhere in its query (including a subquery or a set-operator branch)/SELECT ... INTO/CREATE/ALTER TABLE/DROP/GRANT/REVOKE/OPEN CURSOR/FETCH CURSOR statement runs with no transaction already open - oracle-confirmed each of these silently starts a transaction exactly as if a BEGIN TRANSACTION had been written, with no BEGIN TRANSACTION anywhere in the source text."
---

[SilentScan](../index.md) / [All rules](../rules.md) / [Control flow &amp; transactions](../rules.md#control-flow)

# Unresolved Implicit Transaction

`silentscan/control-flow/unresolved-implicit-transaction`

A medium-confidence or low-confidence finding of this same rule links here too - only the finding's certainty differs, not the underlying issue.

## Why is this an issue?

SET IMPLICIT\_TRANSACTIONS ON, or SET ANSI\_DEFAULTS ON (which switches the same session setting on, and SET ANSI\_DEFAULTS OFF switches it off), is in effect (set earlier in the same module body, the last SET before the statement deciding) when an INSERT/UPDATE/DELETE/MERGE/TRUNCATE TABLE/a SELECT, DECLARE initializer or SET assignment that reads a table, view or table variable anywhere in its query (including a subquery or a set-operator branch)/SELECT ... INTO/CREATE/ALTER TABLE/DROP/GRANT/REVOKE/OPEN CURSOR/FETCH CURSOR statement runs with no transaction already open - oracle-confirmed each of these silently starts a transaction exactly as if a BEGIN TRANSACTION had been written, with no BEGIN TRANSACTION anywhere in the source text. The same reachable-path analysis as the explicit BEGIN TRANSACTION rule then applies: a RETURN/THROW, or the natural end of the module body, reached with no intervening COMMIT/ROLLBACK leaves @@TRANCOUNT elevated by one. A SELECT with no FROM clause and no table-reading subquery, or one whose FROM clause reads only VALUES rows, a table-valued built-in such as STRING\_SPLIT, or a CTE over such sources, is oracle-confirmed to never start a transaction under this setting.

`SET IMPLICIT_TRANSACTIONS ON` changes what opens a transaction - once it's on, the next `INSERT`/`UPDATE`/`DELETE`/`MERGE`/`TRUNCATE TABLE`, a `SELECT ... INTO`, a `SELECT`, `DECLARE` initializer or `SET` assignment that reads a table, view or table variable anywhere in its query (a subquery or a set-operator branch counts), a `CREATE`/`ALTER TABLE`/`DROP`, a `GRANT`/`REVOKE`, or an `OPEN`/`FETCH` against a cursor silently starts a transaction with no `BEGIN TRANSACTION` anywhere in the source text. This is oracle-confirmed directly: each of those statement kinds bumps `@@TRANCOUNT` from 0 to 1 under this setting with no explicit `BEGIN TRANSACTION` at all, and a `SELECT` that reads no table anywhere (no `FROM`, or only `VALUES` rows, a table-valued built-in such as `STRING_SPLIT`, or a CTE over such sources) is oracle-confirmed to never do this.

The same reachable-path analysis this tool already applies to an explicit `BEGIN TRANSACTION` applies here too: a `RETURN`/`THROW`, or the natural end of the module body, reached with no intervening `COMMIT`/`ROLLBACK` after one of these statements ran leaves `@@TRANCOUNT` elevated by one, holding its locks. An unresolved explicit `BEGIN TRANSACTION` is not reported by this tool because the engine raises Msg 266 the moment the procedure returns; oracle-confirmed, this implicit case raises no error at all, so nothing in the code or at run time draws the eye to it.

`SET ANSI_DEFAULTS ON` switches the same setting on, and `SET ANSI_DEFAULTS OFF` switches it off again, so the last of `SET IMPLICIT_TRANSACTIONS` and `SET ANSI_DEFAULTS` before the statement decides, whether they are written as separate statements or in one list such as `SET ANSI_DEFAULTS, IMPLICIT_TRANSACTIONS ON`. A setting changed by a procedure that this one calls is restored when that procedure returns, so it does not carry into the caller.

## How can I fix it?

Ensure every RETURN/THROW path, and the natural end of the module body, is preceded by a matching COMMIT or ROLLBACK once SET IMPLICIT\_TRANSACTIONS ON is in effect - or turn the setting back off if leaving a transaction implicitly open wasn't intended.

### An implicitly opened transaction that is never closed

**Noncompliant code example**

```sql
CREATE PROCEDURE dbo.usp_ProcessOrder
    @OrderId INT
AS
BEGIN
    SET IMPLICIT_TRANSACTIONS ON;
    UPDATE dbo.Orders SET Status = 'Processing' WHERE Id = @OrderId;
    SELECT @OrderId;
END;
```

SET IMPLICIT\_TRANSACTIONS ON turns the UPDATE into the start of a transaction with no BEGIN TRANSACTION written anywhere - the procedure body ends with no COMMIT or ROLLBACK, leaving @@TRANCOUNT elevated by one for the calling session.

**Compliant solution**

```sql
CREATE PROCEDURE dbo.usp_ProcessOrder
    @OrderId INT
AS
BEGIN
    SET IMPLICIT_TRANSACTIONS ON;
    UPDATE dbo.Orders SET Status = 'Processing' WHERE Id = @OrderId;
    COMMIT TRANSACTION;
    SELECT @OrderId;
END;
```

The implicitly opened transaction is committed before the procedure returns on every path, so no locks are left held.

---

Generated by `silentscan rules-doc` from RuleCatalog/RuleDocs - do not hand-edit.
