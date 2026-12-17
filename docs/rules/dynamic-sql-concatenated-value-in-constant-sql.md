---
title: "Concatenated Value In Constant SQL - SilentScan rules"
description: "A value that differs between executions (a runtime value, or one of several constants) is spliced into an EXEC/sp_executesql dynamic SQL string via concatenation rather than passed through sp_executesql's own parameter mechanism - every distinct concatenated value compiles its own cached plan, oracle-confirmed against sys.dm_exec_cached_plans, for statements the engine cannot auto-parameterize (a trivial single-table statement is simple-parameterized into one shared plan and is not reported)."
---

[SilentScan](../index.md) / [All rules](../rules.md) / [Dynamic SQL](../rules.md#dynamic-sql)

# Concatenated Value In Constant SQL

`silentscan/dynamic-sql/concatenated-value-in-constant-sql`

A medium-confidence or low-confidence finding of this same rule links here too - only the finding's certainty differs, not the underlying issue.

## Why is this an issue?

A value that differs between executions (a runtime value, or one of several constants) is spliced into an EXEC/sp\_executesql dynamic SQL string via concatenation rather than passed through sp\_executesql's own parameter mechanism - every distinct concatenated value compiles its own cached plan, oracle-confirmed against sys.dm\_exec\_cached\_plans, for statements the engine cannot auto-parameterize (a trivial single-table statement is simple-parameterized into one shared plan and is not reported). On a database with PARAMETERIZATION FORCED it is reported only for a changing value in a statement the engine does not force-parameterize because it uses variables.

A value that differs between executions - a runtime value, or one of several constants - is spliced into an `EXEC`/`sp_executesql` dynamic SQL string via concatenation rather than authored as one whole literal or passed through `sp_executesql`'s own `@params` mechanism - on ANY call shape, whether the site is a plain `EXEC(string)` or a proper `sp_executesql` call. Every distinct concatenated value compiles its OWN separate cached plan, oracle-confirmed directly against `sys.dm_exec_cached_plans`: two calls differing only in the spliced literal value produced two distinct cached plans, where a genuinely parameterized `sp_executesql` call would have reused one plan across both. Under real query volume with many distinct values, this pollutes the plan cache with near-duplicate plans that differ only in a baked-in literal, wasting cache memory and compilation CPU that a single reusable parameterized plan would have avoided entirely.

This is scoped specifically to a VALUE grammar position, never an identifier one - a concatenated table or column name is a different, often genuinely unavoidable dynamic- object pattern, out of scope for this finding. It also fires even when the call site already uses `sp_executesql` (see the sibling `exec-string-concatenates-parameterizable-value` rule for the sharper claim specific to a plain `EXEC(string)` site) - the plan-cache pollution is real regardless of which mechanism was used to run the assembled text, since the underlying problem is the value ending up baked into the SQL TEXT rather than passed as a real parameter.

It is scoped to statements the engine provably cannot auto-parameterize - one with a join, subquery, GROUP BY, HAVING, DISTINCT, TOP, set operator, CTE, windowed function or OPTION hint. A statement with OPTION (RECOMPILE) leaves no cached plan and is not reported. A trivial statement (a single-table SELECT, DELETE or INSERT ... VALUES) is simple-parameterized by the engine into one shared plan even when the value is concatenated, oracle-confirmed, so it is deliberately not reported.

On a database with `PARAMETERIZATION FORCED` on, the engine replaces most spliced values with parameters, so this finding is reported there only when a changing value lands in a statement that uses variables, which the engine does not force-parameterize. Positions the engine skips have their own forced-parameterization rules.

## How can I fix it?

Pass the value through sp\_executesql's own @params mechanism instead of concatenating it into the SQL text, so one cached plan can be reused across every distinct value.

### A literal value concatenated into an sp\_executesql call's own SQL text

**Noncompliant code example**

```sql
CREATE PROCEDURE dbo.usp_Find @Code VARCHAR(20) AS
BEGIN
    DECLARE @sql NVARCHAR(MAX) = N'SELECT TOP (10) * FROM dbo.T WHERE Code = ''' + @Code + '''';
    EXEC sp_executesql @sql;
END;
```

The proc already reached for sp\_executesql, but @Code was still concatenated directly into the SQL text instead of passed as a real parameter - a different @Code value compiles a whole new cached plan every time, exactly as if sp\_executesql had never been used at all.

**Compliant solution**

```sql
CREATE PROCEDURE dbo.usp_Find @Code VARCHAR(20) AS
BEGIN
    EXEC sp_executesql
        N'SELECT TOP (10) * FROM dbo.T WHERE Code = @Code',
        N'@Code VARCHAR(20)',
        @Code = @Code;
END;
```

@Code is now passed through sp\_executesql's own @params mechanism - the SQL text itself never changes across calls, so one cached plan is reused for every distinct Code value.

---

Generated by `silentscan rules-doc` from RuleCatalog/RuleDocs - do not hand-edit.
