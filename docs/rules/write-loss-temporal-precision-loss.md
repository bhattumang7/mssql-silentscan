---
title: "Temporal Precision Loss - SilentScan rules"
description: "An INSERT/UPDATE or SET variable assignment assigns a DATETIME/DATETIME2/SMALLDATETIME/DATETIMEOFFSET value to a DATE target, or a DATETIME/DATETIME2/SMALLDATETIME value, or a string literal holding an ISO date, to a TIME target - the time-of-day component or the date is silently dropped, with no error."
---

[SilentScan](../index.md) / [All rules](../rules.md) / [Conversions &amp; silent write loss](../rules.md#conversions)

# Temporal Precision Loss

`silentscan/write-loss/temporal-precision-loss`

A medium-confidence or low-confidence finding of this same rule links here too - only the finding's certainty differs, not the underlying issue.

## Why is this an issue?

An INSERT/UPDATE or SET variable assignment assigns a DATETIME/DATETIME2/SMALLDATETIME/DATETIMEOFFSET value to a DATE target, or a DATETIME/DATETIME2/SMALLDATETIME value, or a string literal holding an ISO date, to a TIME target - the time-of-day component or the date is silently dropped, with no error. A source that is provably midnight (date-only string, integer rendered to a string, date-typed operand, day-or-coarser DATEADD over a midnight base) loses nothing and is not reported. Fires when value assigned to a narrower variable; a string holding a date is assigned to a time variable. Never fires when value fits the variable; the string spells a month name and holds no time part; the string holds only a time.

DATE stores only a calendar date - year, month, day - with no time-of-day component at all. DATETIME, DATETIME2, SMALLDATETIME, and DATETIMEOFFSET all store a time component alongside the date (and DATETIMEOFFSET additionally stores a UTC offset). When an INSERT or UPDATE assigns one of these richer temporal values into a DATE target, SQL Server performs an implicit narrowing conversion that keeps the date portion and simply discards everything else - the hour, minute, second, fractional-second, and, for DATETIMEOFFSET, the offset itself. No error is raised; the row commits with a value that looks entirely valid, just silently missing information the source value carried.

This differs from the numeric write-loss cases in one important way: the loss isn't a rounding of the same quantity, it's the outright disappearance of an entire dimension of the data. 2024-03-15T23:47:12.500 and 2024-03-15T00:00:01.000 both collapse to the identical DATE value 2024-03-15 - two events that happened almost a full day apart become indistinguishable once persisted. For any table where the time-of-day genuinely matters - an audit log, an SLA deadline, an appointment slot, anything ordered or compared at sub-day granularity - this silently destroys the ability to answer "when, precisely" after the fact, and there's no way to recover the discarded time component from the DATE column alone.

It's also easy to introduce by accident: GETDATE()/SYSDATETIME() return a full DATETIME2/DATETIME value, and any code path that passes that straight into a column that was modeled (or later narrowed) to DATE loses the time silently, often without the author realizing the column's type had ever been anything other than "the current timestamp."

The opposite half is lost the same way when a DATETIME, DATETIME2 or SMALLDATETIME value is assigned to a TIME target: the time of day is kept and the date is discarded, again with no error.

## How can I fix it?

If the time-of-day is meaningful for this column, widen it back to a temporal type that retains it - DATETIME2 with an explicit precision is usually the right choice for new work, since it also avoids DATETIME's own known rounding-to-1/300-second quirk. If the date-only value is genuinely intended - the column really only ever needs a calendar date, not a moment in time - make that explicit by CASTing the source value to DATE at the call site, so a reader of the query sees the truncation as a deliberate decision rather than an invisible consequence of the column's declared type.

### The current timestamp written into a DATE column

**Noncompliant code example**

```sql
CREATE TABLE dbo.Appointments
(
    AppointmentId INT  NOT NULL PRIMARY KEY,
    ScheduledFor  DATE NOT NULL
);

DECLARE @requestedAt DATETIME2(3) = '2024-03-15T14:30:00.000';

UPDATE dbo.Appointments
SET ScheduledFor = @requestedAt
WHERE AppointmentId = 1;
```

@requestedAt carries a 14:30 time component that ScheduledFor, being DATE, has no room to store - the assignment silently keeps only 2024-03-15 and drops the time entirely.

**Compliant solution**

```sql
CREATE TABLE dbo.Appointments
(
    AppointmentId INT         NOT NULL PRIMARY KEY,
    ScheduledFor  DATETIME2(3) NOT NULL
);

DECLARE @requestedAt DATETIME2(3) = '2024-03-15T14:30:00.000';

UPDATE dbo.Appointments
SET ScheduledFor = @requestedAt
WHERE AppointmentId = 1;
```

ScheduledFor is now DATETIME2(3), the same precision as the source value, so the 14:30 time-of-day is preserved instead of being silently dropped.

---

Generated by `silentscan rules-doc` from RuleCatalog/RuleDocs - do not hand-edit.
