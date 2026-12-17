---
title: "Check Constraint NULL Not Handled - SilentScan rules"
description: "A nullable column's own CHECK constraint predicate compares that column - directly or through null-propagating arithmetic, string or date built-ins - with no IS NULL/IS NOT NULL test against it anywhere in the predicate - SQL Server's three-valued logic means a comparison against NULL evaluates to UNKNOWN, never FALSE, and a CHECK constraint only rejects a row when its predicate is FALSE, so a NULL value silently passes a constraint that reads as if it forbids bad data."
---

[SilentScan](../index.md) / [All rules](../rules.md) / [Catalog, indexes &amp; settings](../rules.md#catalog)

# Check Constraint NULL Not Handled

`silentscan/catalog/check-constraint-null-not-handled`

A medium-confidence or low-confidence finding of this same rule links here too - only the finding's certainty differs, not the underlying issue.

## Why is this an issue?

A nullable column's own CHECK constraint predicate compares that column - directly or through null-propagating arithmetic, string or date built-ins - with no IS NULL/IS NOT NULL test against it anywhere in the predicate - SQL Server's three-valued logic means a comparison against NULL evaluates to UNKNOWN, never FALSE, and a CHECK constraint only rejects a row when its predicate is FALSE, so a NULL value silently passes a constraint that reads as if it forbids bad data. Fires when check constraint without a null test. Never fires when check constraint with a null test.

SQL Server predicate evaluation is three-valued, not two-valued: any comparison involving NULL evaluates to UNKNOWN, not FALSE. A CHECK constraint only rejects a row when its predicate evaluates to FALSE for that row - UNKNOWN is treated the same as TRUE for the purpose of accepting or rejecting the row, exactly like a WHERE clause treats UNKNOWN rows as "don't include" rather than "actively excluded", except here the polarity works in the row's favor: an UNKNOWN CHECK result lets the row through.

That means a CHECK constraint on a nullable column that never explicitly tests that column for NULL doesn't do what its own text suggests. CHECK (Age &gt; 0) on a nullable Age column reads as "Age must be positive" - but a row with Age = NULL evaluates NULL &gt; 0 to UNKNOWN, not FALSE, so the constraint doesn't reject it. The constraint silently permits exactly the value a reader would assume it forbids, and there's no error, no warning, nothing in the DDL that flags the gap - only working through the three-valued-logic truth table for a NULL input reveals it.

This matters most for constraints that read as gatekeeping rules ("must be positive", "must be one of these codes", "must be after this date") - the author's intent is almost always to forbid bad data, and NULL sailing through untested is very rarely the intended behavior, which is exactly what makes this a routine, unnoticed data-quality hole rather than a deliberate design choice.

The rule reports a column only when NULL really reaches a comparison as UNKNOWN: the column is compared directly or through null-propagating arithmetic, string, date or CAST/CONVERT expressions. A column that is only reached through ISNULL/COALESCE, a CASE expression or a user-defined function is not reported - there the NULL is replaced or decided by other code, so the predicate evaluates to TRUE or FALSE instead of UNKNOWN.

## How can I fix it?

Add an explicit IS NULL or IS NOT NULL test for the column in the CHECK constraint's own predicate, so a NULL value isn't silently accepted through three-valued logic. If NULL is meant to be an allowed state for the column (e.g. "positive, or not yet known"), write that intent directly: CHECK (Age &gt; 0 OR Age IS NULL). If NULL should genuinely be forbidden alongside non-positive values, make that explicit too: CHECK (Age IS NOT NULL AND Age &gt; 0). Either version makes the constraint's actual behavior match its own wording, instead of leaving the NULL case to fall out of three-valued logic by accident.

### CHECK (Age &gt; 0) silently admits NULL

**Noncompliant code example**

```sql
CREATE TABLE dbo.Users
(
    UserId INT NOT NULL PRIMARY KEY,
    Age    INT NULL,
    CONSTRAINT CK_Users_Age CHECK (Age > 0)
);

INSERT INTO dbo.Users (UserId, Age) VALUES (1, NULL);
```

NULL &gt; 0 evaluates to UNKNOWN, not FALSE, so the CHECK doesn't reject the row - the INSERT succeeds even though the constraint reads as forbidding non-positive ages.

**Compliant solution**

```sql
CREATE TABLE dbo.Users
(
    UserId INT NOT NULL PRIMARY KEY,
    Age    INT NULL,
    CONSTRAINT CK_Users_Age CHECK (Age IS NOT NULL AND Age > 0)
);
```

NULL is now tested explicitly, so an INSERT with Age = NULL evaluates the AND to FALSE and is rejected - matching what the constraint's wording already implied.

### Making NULL an intentionally allowed state instead

**Noncompliant code example**

```sql
CREATE TABLE dbo.Users
(
    UserId INT NOT NULL PRIMARY KEY,
    Age    INT NULL,
    CONSTRAINT CK_Users_Age CHECK (Age > 0)
);
```

The constraint's own text gives no indication that NULL is meant to be allowed - the fact that it currently is comes only from three-valued logic, not from an explicit choice.

**Compliant solution**

```sql
CREATE TABLE dbo.Users
(
    UserId INT NOT NULL PRIMARY KEY,
    Age    INT NULL,
    CONSTRAINT CK_Users_Age CHECK (Age > 0 OR Age IS NULL)
);
```

Behaves identically to the original at runtime, but now the predicate itself documents that NULL ('age not yet known') is a deliberately permitted state, not an accident of NULL comparison semantics.

---

Generated by `silentscan rules-doc` from RuleCatalog/RuleDocs - do not hand-edit.
