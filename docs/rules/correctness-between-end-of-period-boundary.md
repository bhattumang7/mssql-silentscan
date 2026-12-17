---
title: "Between End Of Period Boundary - SilentScan rules"
description: "The upper bound of a range on a date and time column stops short of the end of its last period - a BETWEEN, or a &gt;= / &lt;= pair, whose upper bound is a date with no time of day (a date-only literal or a DATE value) on a DATETIME, SMALLDATETIME, DATETIME2 or DATETIMEOFFSET column keeps only midnight of the last day, and a time-of-day literal with fewer fractional digits than the column leaves a gap before the next second."
---

[SilentScan](../index.md) / [All rules](../rules.md) / [Silently wrong results](../rules.md#wrong-results)

# Between End Of Period Boundary

`silentscan/correctness/between-end-of-period-boundary`

A medium-confidence or low-confidence finding of this same rule links here too - only the finding's certainty differs, not the underlying issue.

## Why is this an issue?

The upper bound of a range on a date and time column stops short of the end of its last period - a BETWEEN, or a &gt;= / &lt;= pair, whose upper bound is a date with no time of day (a date-only literal or a DATE value) on a DATETIME, SMALLDATETIME, DATETIME2 or DATETIMEOFFSET column keeps only midnight of the last day, and a time-of-day literal with fewer fractional digits than the column leaves a gap before the next second. A correctness bug, not a sargability one: the later rows are silently excluded. Rewrite as &gt;= start AND &lt; (start of the next period) instead. Fires when a DATETIME2 column is compared with BETWEEN against an upper bound literal with fewer fractional digits than the column's scale; a TIME column is compared with BETWEEN against an upper bound literal with fewer fractional digits than the column's scale; a DATETIMEOFFSET column is compared with BETWEEN against an upper bound literal with fewer fractional digits than the column's scale; a DATETIME column is BETWEEN bounds whose upper one is a date-only literal; a SMALLDATETIME column is BETWEEN bounds whose upper one is a date-only literal; a DATETIME2(0) column is BETWEEN bounds whose upper one is a date-only literal; a &gt;= and &lt;= range on one column closes with a date-only literal; the upper bound is a DATE value. Never fires when the literal reaches the last DATETIME tick of the day; the range ends before the next day; the range is written as a half-open &gt;= start AND &lt; next-period comparison.

`BETWEEN` on a date/time column is inclusive on both ends, which makes writing an "end of period" upper bound as a literal deceptively easy to get wrong: the literal can only ever carry as many fractional-second digits as someone typed, but the column's own declared precision (TIME/DATETIME2/DATETIMEOFFSET can all go to 7 fractional digits) may carry more. `WHERE OccurredAt BETWEEN '2024-01-01' AND '2024-12-31 23:59:59.997'` against a `DATETIME2(7)` column looks like it covers the whole year, but a row stamped `2024-12-31 23:59:59.9999999` - a value later in the same second than the literal's own three fractional digits reach - compares greater than the upper bound and is silently excluded. Nothing about the query fails or warns; it simply returns one row fewer than the author intended, for exactly the rows that occurred in the precision gap between the literal's own digits and the column's real declared scale.

The same happens with a date that has no time of day. On a `DATETIME`, `SMALLDATETIME`, `DATETIME2` or `DATETIMEOFFSET` column, `BETWEEN '2024-01-01' AND '2024-12-31'`, a `>=` / `<=` pair, or an upper bound of type `DATE` (`EOMONTH(...)`, a `DATE` parameter) ends at midnight of the last day and leaves out the rest of it. A lone `<=` with no lower bound is not reported.

This is the well-documented "bad habit" of using BETWEEN for a date range (the canonical write-up traces back to Aaron Bertrand's widely-cited piece on exactly this bug), reported here as a correctness defect rather than a sargability one: the predicate can still seek an index perfectly well, but the row set it returns is wrong. It's classified alongside this tool's other silent-data-loss findings for that reason - the query runs, returns a plausible result, and nothing about the output signals that specific rows were dropped.

## How can I fix it?

Rewrite the predicate as `>= start AND < (start of the next period)` instead of `BETWEEN start AND end` - a half-open range has no precision gap to fall into, regardless of the column's declared fractional-second scale.

### A year-end BETWEEN literal narrower than the column's own precision

**Noncompliant code example**

```sql
CREATE TABLE dbo.Events
(
    EventId    INT NOT NULL PRIMARY KEY,
    OccurredAt DATETIME2(7) NOT NULL
);

SELECT EventId
FROM dbo.Events
WHERE OccurredAt BETWEEN '2024-01-01' AND '2024-12-31 23:59:59.997';
```

OccurredAt is DATETIME2(7), but the upper bound literal only carries 3 fractional digits - a row stamped 2024-12-31 23:59:59.9999999 falls after the literal and is silently excluded, even though it's plainly within 2024.

**Compliant solution**

```sql
SELECT EventId
FROM dbo.Events
WHERE OccurredAt >= '2024-01-01' AND OccurredAt < '2025-01-01';
```

The half-open range has no upper-bound precision to fall short of - every value in 2024, regardless of its fractional-second digits, satisfies OccurredAt &lt; '2025-01-01'.

## Verified by an automated test

This exact pattern also has a real, checked-in regression fixture in this tool's own test suite:

`tests/SilentScan.Tests/fixtures/tier1/TEMPORAL_BOUNDARY_PRECISION_fires.sql`

```sql
-- Source: Aaron Bertrand, "Bad Habits: Using BETWEEN" (sqlblog.org / mssqltips.com) - the
-- widely-cited, canonical write-up of exactly this bug: BETWEEN with an end-of-period literal
-- silently excludes rows whose value falls in the precision gap between the literal's own
-- fractional-second digits and the column's real declared precision. Oracle-confirmed directly
-- against this exact shape: a DATETIME2(7) row at 2024-12-31 23:59:59.9999999 is silently
-- dropped by this query's own WHERE clause.
CREATE TABLE dbo.Events
(
    EventId    INT NOT NULL PRIMARY KEY,
    OccurredAt DATETIME2(7) NOT NULL
);
GO

SELECT EventId
FROM dbo.Events
WHERE OccurredAt BETWEEN '2024-01-01' AND '2024-12-31 23:59:59.997';
```

`tests/SilentScan.Tests/fixtures/tier1/TEMPORAL_BOUNDARY_PRECISION_clean.sql`

```sql
-- Near-miss sibling of TEMPORAL_BOUNDARY_PRECISION_fires.sql, from the same Aaron Bertrand
-- article: the precision-correct rewrite (>= start AND < start-of-next-period) has no boundary
-- literal for this rule to compare a fractional-digit count against at all - not a BETWEEN
-- predicate, so it's structurally out of scope for this rule. Must NOT fire.
CREATE TABLE dbo.Events
(
    EventId    INT NOT NULL PRIMARY KEY,
    OccurredAt DATETIME2(7) NOT NULL
);
GO

SELECT EventId
FROM dbo.Events
WHERE OccurredAt >= '2024-01-01' AND OccurredAt < '2025-01-01';
```

---

Generated by `silentscan rules-doc` from RuleCatalog/RuleDocs - do not hand-edit.
