---
title: "Float Order Dependent Aggregate - SilentScan rules"
description: "SUM/AVG/PRODUCT/VAR/VARP/STDEV/STDEVP is applied to a float/real (approximate, IEEE-754) column, or to an arithmetic/CAST/CONVERT expression whose result type is float/real (including one built from a float literal constant) - oracle-confirmed these aggregates accumulate their running result in an order that depends on plan shape (serial vs parallel, degree of parallelism), so the identical aggregate over identical data can return a different bit pattern across runs."
---

[SilentScan](../index.md) / [All rules](../rules.md) / [Predicates &amp; parameters](../rules.md#predicates)

# Float Order Dependent Aggregate

`silentscan/predicates/float-order-dependent-aggregate`

A medium-confidence or low-confidence finding of this same rule links here too - only the finding's certainty differs, not the underlying issue.

## Why is this an issue?

SUM/AVG/PRODUCT/VAR/VARP/STDEV/STDEVP is applied to a float/real (approximate, IEEE-754) column, or to an arithmetic/CAST/CONVERT expression whose result type is float/real (including one built from a float literal constant) - oracle-confirmed these aggregates accumulate their running result in an order that depends on plan shape (serial vs parallel, degree of parallelism), so the identical aggregate over identical data can return a different bit pattern across runs. VAR/VARP/STDEV/STDEVP are flagged unconditionally regardless of the argument's declared type - oracle-confirmed they always compute internally in floating point and always return float, so the same plan-shape-dependent rounding applies even over an INT column. MIN/MAX/COUNT are not affected and are not flagged. Fires when sum over float column. Never fires when sum over int column.

`SUM`, `AVG`, `PRODUCT`, `VAR`, `VARP`, `STDEV`, and `STDEVP` accumulate their result by repeatedly combining IEEE-754 binary floating-point values, and binary floating-point addition and multiplication are not associative: `(a + b) + c` and `a + (b + c)` can produce different bit patterns for the same three inputs, because each intermediate result is rounded to the nearest representable value before the next operation happens. The engine gives no guarantee about the order in which rows are fed into one of these aggregates - a serial plan may accumulate them in storage order, a parallel plan splits the rows across threads and combines their partial sums in whatever order the threads finish, and neither order is fixed across runs, degrees of parallelism, or SQL Server versions. The result: the identical aggregate query, run twice against identical unchanged data, can return a different bit pattern purely because the optimizer chose a different plan shape or scheduled the parallel threads differently - with no error, no warning, and no code change to point at.

The same risk applies whenever the value actually fed to `SUM`/`AVG`/`PRODUCT` is float/real, even when the underlying column is not: an arithmetic expression (`Amount * Rate`), a `CAST`/`CONVERT` to `FLOAT`/`REAL`, or an expression that only becomes float/real because a float literal constant (e.g. `1.5e0`) participates in it, are all accumulated in the same plan-shape-dependent order as a bare float column would be.

`VAR`, `VARP`, `STDEV`, and `STDEVP` are flagged unconditionally, regardless of the argument's declared type: these four always compute internally in floating point and always return `float`, even over an `INT` or `DECIMAL` column, so the same plan-shape-dependent rounding applies whether or not the source column itself is float/real.

`MIN`, `MAX`, and `COUNT`/`COUNT_BIG` are not affected and are not flagged by this rule: `MIN`/`MAX` only ever compare values against each other rather than combining them arithmetically, and `COUNT`/`COUNT_BIG` never touch the aggregated column's value at all - none of the three has an accumulation order for floating-point rounding error to depend on.

## How can I fix it?

### SUM over a FLOAT column can return a different result across plan shapes

**Noncompliant code example**

```sql
CREATE TABLE dbo.SensorReadings
(
    ReadingId  INT   NOT NULL PRIMARY KEY,
    Value      FLOAT NOT NULL
);

SELECT SUM(Value) AS Total
FROM dbo.SensorReadings;
```

SUM accumulates Value in whatever order the chosen plan happens to process rows - a serial plan and a parallel plan (or two parallel plans with a different degree of parallelism) can legitimately combine the same rows in a different order and return a different bit pattern for Total, with no error raised either time.

**Compliant solution**

```sql
CREATE TABLE dbo.SensorReadings
(
    ReadingId  INT             NOT NULL PRIMARY KEY,
    Value      DECIMAL(18, 6)  NOT NULL
);

SELECT SUM(Value) AS Total
FROM dbo.SensorReadings;
```

DECIMAL is an exact base-10 type, so summing it produces the same exact result regardless of the order the plan happens to combine rows in. Where FLOAT is genuinely required, treat SUM/AVG/PRODUCT/VAR/VARP/STDEV/STDEVP results over it as reproducible only up to floating-point rounding error, not bit-for-bit stable across runs.

### SUM over an arithmetic expression that resolves to FLOAT is order-dependent too

**Noncompliant code example**

```sql
CREATE TABLE dbo.SensorReadings
(
    ReadingId  INT   NOT NULL PRIMARY KEY,
    Quantity   INT   NOT NULL,
    UnitPrice  FLOAT NOT NULL
);

SELECT SUM(Quantity * UnitPrice) AS Total
FROM dbo.SensorReadings;
```

Quantity \* UnitPrice resolves to FLOAT because UnitPrice is FLOAT, so SUM still accumulates a FLOAT value per row - the expression is not a bare float column, but the aggregate's running result is exactly as plan-shape-dependent as SUM(UnitPrice) would be.

**Compliant solution**

```sql
CREATE TABLE dbo.SensorReadings
(
    ReadingId  INT             NOT NULL PRIMARY KEY,
    Quantity   INT             NOT NULL,
    UnitPrice  DECIMAL(18, 6)  NOT NULL
);

SELECT SUM(Quantity * UnitPrice) AS Total
FROM dbo.SensorReadings;
```

With UnitPrice declared DECIMAL, Quantity \* UnitPrice resolves to an exact DECIMAL value, so SUM's result no longer depends on accumulation order.

---

Generated by `silentscan rules-doc` from RuleCatalog/RuleDocs - do not hand-edit.
