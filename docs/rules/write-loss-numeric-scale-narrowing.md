---
title: "Numeric Scale Narrowing - SilentScan rules"
description: "An INSERT/UPDATE, SET/SELECT variable assignment, scalar-function RETURN, parameter default value, or proc-call argument assigns a numeric value (DECIMAL/NUMERIC or MONEY/SMALLMONEY), or a literal string spelling more decimal places than the target keeps, to a target with a smaller effective scale - digits past the target's scale are silently lost, with no error (a DECIMAL/NUMERIC value into an integer type truncates, other pairs round)."
---

[SilentScan](../index.md) / [All rules](../rules.md) / [Conversions &amp; silent write loss](../rules.md#conversions)

# Numeric Scale Narrowing

`silentscan/write-loss/numeric-scale-narrowing`

A medium-confidence or low-confidence finding of this same rule links here too - only the finding's certainty differs, not the underlying issue.

## Why is this an issue?

An INSERT/UPDATE, SET/SELECT variable assignment, scalar-function RETURN, parameter default value, or proc-call argument assigns a numeric value (DECIMAL/NUMERIC or MONEY/SMALLMONEY), or a literal string spelling more decimal places than the target keeps, to a target with a smaller effective scale - digits past the target's scale are silently lost, with no error (a DECIMAL/NUMERIC value into an integer type truncates, other pairs round). Fires when value assigned to a narrower variable; value returned through a narrower return type; default value finer than the parameter. Never fires when value fits the variable; value fits the return type; default value fits the parameter.

DECIMAL/NUMERIC is defined by two numbers: precision (total significant digits) and scale (digits to the right of the decimal point). Scale is fixed at the column's own definition - a DECIMAL(10,2) column can never hold more than two digits after the point, no matter what value is assigned to it. When an INSERT or UPDATE assigns a DECIMAL/NUMERIC source value whose own scale is larger than the target column's scale - for example a DECIMAL(18,6) computation written into a DECIMAL(10,2) column - SQL Server does not reject the assignment or raise a truncation error. It silently rounds the value to the target's scale and stores the rounded result.

A scalar function's RETURN is subject to the same rounding: the returned value is converted to the declared RETURNS type, so a value with more digits after the point than the declared scale reaches the caller already rounded. A parameter's default value is rounded the same way when the procedure runs without that argument.

This is easy to miss precisely because DECIMAL-to-DECIMAL narrowing looks like it "should" be safe - both sides are exact numeric types, unlike the approximate-to-exact case, so there's no obvious representational mismatch to raise suspicion. But scale narrowing still discards real digits: a computation that intentionally carries extra scale through several steps to preserve precision (a currency conversion, a unit price times a fractional quantity, an accumulated interest calculation) loses that extra precision the instant it's persisted into a narrower column, and every digit past the target's scale is gone with no error and no log of what was rounded away.

Between DECIMAL, NUMERIC, and MONEY types the engine rounds half away from zero. A DECIMAL/NUMERIC value assigned into an integer type is truncated instead (7.89 becomes 7), while a MONEY/SMALLMONEY value is rounded (7.89 becomes 8). Either way the loss can be small per row, but it compounds across aggregations: summing a column of rounded values after the fact does not reproduce what summing the unrounded values would have given, and reconciliation against an external system that kept the extra scale can drift by fractions of a cent per row, invisible until totals are compared line by line.

A literal string such as '123.4567' assigned to a DECIMAL(9,2) or MONEY target is converted and rounded the same way, again with no error.

## How can I fix it?

Widen the target column's DECIMAL/NUMERIC scale to match (or exceed) the scale of the values being written into it, if the extra precision is actually meaningful downstream. If the extra digits genuinely don't matter for this column - for example a display price that's always meant to be two-decimal currency - round the value explicitly with ROUND() to the target's own scale before assigning it, so the rounding is a decision visible in the query text rather than an invisible side effect of the column's definition.

### A six-decimal calculation written into a two-decimal column

**Noncompliant code example**

```sql
CREATE TABLE dbo.InvoiceLines
(
    InvoiceLineId INT           NOT NULL PRIMARY KEY,
    LineTotal     DECIMAL(10,2) NOT NULL
);

DECLARE @unitPrice DECIMAL(18,6) = 19.995000;
DECLARE @quantity  DECIMAL(18,6) = 3.333333;

UPDATE dbo.InvoiceLines
SET LineTotal = @unitPrice * @quantity
WHERE InvoiceLineId = 1;
```

@unitPrice \* @quantity evaluates at a scale far beyond 2 digits; assigning it into LineTotal DECIMAL(10,2) silently rounds it to two decimal places with no error, discarding the extra precision the calculation carried.

**Compliant solution**

```sql
CREATE TABLE dbo.InvoiceLines
(
    InvoiceLineId INT            NOT NULL PRIMARY KEY,
    LineTotal     DECIMAL(20,12) NOT NULL
);

DECLARE @unitPrice DECIMAL(18,6) = 19.995000;
DECLARE @quantity  DECIMAL(18,6) = 3.333333;

UPDATE dbo.InvoiceLines
SET LineTotal = @unitPrice * @quantity
WHERE InvoiceLineId = 1;
```

DECIMAL(18,6) \* DECIMAL(18,6) produces a result scale of 6+6=12, not 6 - LineTotal is widened to DECIMAL(20,12) to actually hold that scale, so no digits are silently rounded away on write.

---

Generated by `silentscan rules-doc` from RuleCatalog/RuleDocs - do not hand-edit.
