---
title: "Plus Operator NULL Propagation - SilentScan rules"
description: "Unlike CONCAT(), which treats a NULL operand as an empty string, the + operator propagates a single NULL operand to NULL for the whole concatenation with no error raised."
---

[SilentScan](../index.md) / [All rules](../rules.md) / [Silently wrong results](../rules.md#wrong-results)

# Plus Operator NULL Propagation

`silentscan/predicate/plus-operator-null-propagation`

A medium-confidence or low-confidence finding of this same rule links here too - only the finding's certainty differs, not the underlying issue.

## Why is this an issue?

Unlike CONCAT(), which treats a NULL operand as an empty string, the + operator propagates a single NULL operand to NULL for the whole concatenation with no error raised. A string variable that accumulates a column over the rows of a SELECT (@s += col or @s = @s + col) becomes NULL at the first NULL value and stays NULL. Fires when a + concatenation between string operands includes a nullable column with no guard; the nullable column sits inside a longer + chain; a string variable accumulates a nullable column with += over a SELECT; a string variable is assigned itself plus a nullable column over a SELECT; the accumulated chain includes a nullable column. Never fires when the accumulated operand is guarded; the accumulated column is NOT NULL; the SELECT filters the NULL rows out; every column operand is declared NOT NULL; the nullable operand is wrapped in ISNULL; the nullable operand is wrapped in COALESCE; the query filters the column with IS NOT NULL; the query filters the column with a comparison, which discards NULL rows; the query filters the column with LIKE, which discards NULL rows; the query filters the column with IN, which discards NULL rows; the query filters the column with BETWEEN, which discards NULL rows; the query filters the column with NOT LIKE, which discards NULL rows; the query filters the column with NOT IN over a value list, which discards NULL rows; a HAVING predicate filters the grouped column; an inner join condition filters the column; CONCAT\_NULL\_YIELDS\_NULL is switched off on every branch before the statement; a defining common table expression already removes the null rows; a defining derived table already removes the null rows.

Under SQL Server's default session settings (CONCAT\_NULL\_YIELDS\_NULL ON, the ANSI standard and default behavior since SQL Server 2005), the `+` operator between string-typed operands propagates NULL: if any single operand in a `+` chain is NULL, the entire expression evaluates to NULL, not to the concatenation of whatever the non-NULL operands were. `'Mr. ' + NULL + ' Smith'` is NULL in its entirety - not `'Mr.  Smith'` with a gap where the middle operand would have been. This is standard, documented behavior, not a bug in the engine - but it's routinely not what the author of a display-string or full-name-building expression actually wants, and there's no error, warning, or type mismatch to flag the mismatch between intent and behavior; the expression simply evaluates to NULL and whatever consumes it - a report column, an email subject line, a WHERE clause - silently receives nothing.

The setting is honored at every compatibility level, including the newest: an explicit `SET CONCAT_NULL_YIELDS_NULL OFF` makes `+` treat NULL as an empty string instead, for as long as that setting stays in effect. It is not forced on or locked - a module that runs with it OFF genuinely does not exhibit the NULL-propagation behavior described here.

A chain inside a scalar subquery whose result is the non-final argument of ISNULL or COALESCE is not reported either: a NULL from the concatenation is replaced there, so the enclosing expression never sees it.

One idiom is deliberately not reported: a `+` expression selected by a query that ends in `FOR XML PATH`, the classic string-aggregation pattern (`SELECT ',' + Name ... FOR XML PATH('')`). There the NULL operand removes that row's whole contribution, delimiter included, which is what the idiom relies on; guarding the operand with ISNULL would instead leave a stray delimiter for every NULL row.

CONCAT(), added in SQL Server 2012, was specifically designed to behave differently: it treats a NULL argument as an empty string rather than propagating it, so `CONCAT('Mr. ', NULL, ' Smith')` evaluates to `'Mr.  Smith'`. The two functions are easy to conflate because they look interchangeable for concatenating fixed literals, and the difference only becomes observable the moment a genuinely NULL-capable column enters the expression - exactly the case that's hardest to catch in code review, since a reviewer has to separately know, for every operand, whether the underlying column allows NULL, rather than being able to see the bug in the `+` expression itself.

The failure mode compounds in exactly the columns most likely to carry NULL in real data - an optional middle name, an unset suffix, a not-yet-filled-in address line 2 - so the rows most likely to trigger it are also the rows an author is least likely to have tested against, since a happy-path test with all fields populated never exercises the NULL-propagation branch at all.

## How can I fix it?

Either wrap the nullable operand in ISNULL(column, '') or COALESCE(column, '') so a NULL contributes an empty string to the chain instead of nulling the whole expression, or replace the `+` chain with CONCAT(), which applies exactly that NULL-to-empty-string treatment to every argument automatically, without needing a guard on each one individually.

### A NULL middle name nulls out the entire display name

**Noncompliant code example**

```sql
CREATE TABLE dbo.People
(
    PersonId   INT          NOT NULL PRIMARY KEY,
    FirstName  VARCHAR(50)  NOT NULL,
    MiddleName VARCHAR(50)  NULL,
    LastName   VARCHAR(50)  NOT NULL
);

SELECT PersonId,
       FirstName + ' ' + MiddleName + ' ' + LastName AS DisplayName
FROM dbo.People;
```

For any row where MiddleName is NULL - the common case for most people - the entire DisplayName expression evaluates to NULL, not 'FirstName LastName' with the middle name simply omitted.

**Compliant solution**

```sql
SELECT PersonId,
       CONCAT(FirstName, ' ', MiddleName, ' ', LastName) AS DisplayName
FROM dbo.People;
```

CONCAT() treats a NULL MiddleName as an empty string, so DisplayName still resolves to 'FirstName  LastName' instead of collapsing to NULL.

---

Generated by `silentscan rules-doc` from RuleCatalog/RuleDocs - do not hand-edit.
