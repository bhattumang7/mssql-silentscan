---
title: "Cast Or Convert On Column - SilentScan rules"
description: "A column has CAST, CONVERT, TRY_CAST or TRY_CONVERT applied to it inside a predicate."
---

[SilentScan](../index.md) / [All rules](../rules.md) / [Sargability &amp; index shape](../rules.md#sargability)

# Cast Or Convert On Column

`silentscan/tier1/cast-or-convert-on-column`

A medium-confidence or low-confidence finding of this same rule links here too - only the finding's certainty differs, not the underlying issue.

## Why is this an issue?

A column has CAST, CONVERT, TRY\_CAST or TRY\_CONVERT applied to it inside a predicate. Fires when wrapped column predicate; CONVERT takes a style that is not a literal, which the engine cannot seek through even for a conversion that otherwise seeks; the conversion is the definition of a deterministic computed column of the table that no enabled index leads with, so the optimizer replaces the expression with that column and the seek on the base column that this conversion would otherwise keep is lost. Never fires when residual beside a key seek; CONVERT takes a literal style over a conversion that keeps the seek; CONVERT takes a style built only from constants, which the engine folds before it seeks; the conversion is the definition of a computed column that leads an enabled index, which the optimizer matches to seek that column's index.

CAST/CONVERT applied directly to a column inside a predicate is a specific case of the general function-wrapped-column problem: the predicate's real comparison target is the converted value, not the column's stored bytes, so an index on the raw column can't be seeked. This shows up constantly in code written against a mismatched type - a VARCHAR column compared to an INT parameter, or an INT column explicitly CAST to VARCHAR to compare against a string literal. Sometimes the CAST is written explicitly by the author; just as often it's the engine inserting an IMPLICIT conversion because the two sides of a comparison have different types and SQL Server's own data-type precedence rules decide which side gets converted (see the ScanForced/RangeSeek verdicts for that automatic case). This rule covers the explicit form, where the CAST or CONVERT is written directly in the source text around the column.

Unlike a genuine data-transformation need, this conversion is usually incidental - the schema drifted, or a parameter was declared with the wrong type, and the CAST was added to make the comparison compile rather than to express anything about the data. The fix is almost always to correct the type mismatch at its source instead of paying for it on every execution.

Oracle-confirmed exceptions are not reported, because the column's index is still seeked: a cast inside the numeric family or inside the date/time family; a cast of a VARCHAR or CHAR column with a Windows collation to an NVARCHAR or NCHAR that is at least as wide and not MAX; and a cast of a nullable string or binary column to its own type and length, written without a CONVERT style. A SQL collation, a narrower or MAX target, a NOT NULL column cast to its own type, or a COLLATE clause that changes the collation all lose the seek.

## How can I fix it?

Match the comparison value's type to the column's own declared type, so no conversion of the column is needed at all. If the value is a parameter or variable, declare it with the column's type directly. If the value is a literal, most literals adapt automatically once the parameter/variable does. If the column's own type is genuinely wrong for what it stores (an INT column holding values that are really text, for example), the durable fix is a schema change - altering the column's type - not a CAST at every call site that touches it.

### An INT column CAST to VARCHAR for a string comparison

**Noncompliant code example**

```sql
CREATE TABLE dbo.Invoices
(
    InvoiceId INT NOT NULL PRIMARY KEY,
    AccountNo INT NOT NULL
);
CREATE INDEX IX_Invoices_AccountNo ON dbo.Invoices(AccountNo);

SELECT InvoiceId
FROM dbo.Invoices
WHERE CAST(AccountNo AS VARCHAR(20)) = '4402';
```

CAST(AccountNo AS VARCHAR(20)) must run per row before the string comparison, so IX\_Invoices\_AccountNo can never be seeked.

**Compliant solution**

```sql
SELECT InvoiceId
FROM dbo.Invoices
WHERE AccountNo = 4402;
```

Comparing against the INT literal directly needs no conversion of the column at all - the index seeks normally.

## Verified by an automated test

This exact pattern also has a real, checked-in regression fixture in this tool's own test suite:

`tests/SilentScan.Tests/fixtures/tier1/CAST_CONVERT_ON_COLUMN_fires.sql`

```sql
CREATE TABLE dbo.Orders
(
    OrderId     INT          NOT NULL PRIMARY KEY,
    CreatedDate DATETIME     NOT NULL
);
GO
CREATE INDEX IX_Orders_CreatedDate ON dbo.Orders(CreatedDate);
GO

SELECT OrderId
FROM dbo.Orders
WHERE CAST(CreatedDate AS VARCHAR(30)) BETWEEN '2016-02-01' AND '2016-02-08';
```

`tests/SilentScan.Tests/fixtures/tier1/CAST_CONVERT_ON_COLUMN_clean.sql`

```sql
-- Near-miss for CAST_CONVERT_ON_COLUMN: same range-scan intent as the forum
-- example this rule is sourced from, but rewritten sargable - the column is
-- compared directly, with the cast applied to the literal bounds instead.
-- Must NOT fire (only the column side matters per CLAUDE.md's direction rule).
CREATE TABLE dbo.Orders
(
    OrderId     INT      NOT NULL PRIMARY KEY,
    CreatedDate DATETIME NOT NULL
);
GO
CREATE INDEX IX_Orders_CreatedDate ON dbo.Orders(CreatedDate);
GO

SELECT OrderId
FROM dbo.Orders
WHERE CreatedDate >= CAST('2016-02-01' AS DATETIME)
  AND CreatedDate <  CAST('2016-02-09' AS DATETIME);
```

---

Generated by `silentscan rules-doc` from RuleCatalog/RuleDocs - do not hand-edit.
