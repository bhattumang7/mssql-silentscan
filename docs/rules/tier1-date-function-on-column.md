---
title: "Date Function On Column - SilentScan rules"
description: "A date-part function (YEAR/MONTH/DAY/DATEPART/DATEDIFF/DATEADD/DATENAME) wraps a column inside a predicate, forcing a scan - a sargable rewrite (a literal date range instead) usually restores the seek."
---

[SilentScan](../index.md) / [All rules](../rules.md) / [Sargability &amp; index shape](../rules.md#sargability)

# Date Function On Column

`silentscan/tier1/date-function-on-column`

A medium-confidence or low-confidence finding of this same rule links here too - only the finding's certainty differs, not the underlying issue.

## Why is this an issue?

A date-part function (YEAR/MONTH/DAY/DATEPART/DATEDIFF/DATEADD/DATENAME) wraps a column inside a predicate, forcing a scan - a sargable rewrite (a literal date range instead) usually restores the seek. Fires when wrapped column predicate. Never fires when residual beside a key seek.

YEAR(OrderDate) = 2018, DATEDIFF(day, OrderDate, GETDATE()) &lt; 30, MONTH(OrderDate) = 6 - date-part extraction is one of the most common places this rule fires, because "find everything from this year/month/the last N days" is such a routine business question. Every one of these wraps the date column in a function whose output - a plain integer year, a day count, a month number - is what actually gets compared, not the date value itself. The index on the date column is sorted by date, not by "what year this date falls in", so it can't be seeked for a predicate phrased that way, and the engine falls back to evaluating the function per row across a full scan.

The good news is that almost every date-part predicate has an exactly equivalent literal date-range rewrite, because a date-part extraction is really asking "does this date fall within a certain period" - which a plain &gt;= / &lt; range against the raw column answers identically, and ranges are exactly what a B-tree index seeks efficiently.

## How can I fix it?

Convert the date-part condition into an equivalent range against the bare column. YEAR(OrderDate) = 2018 becomes OrderDate &gt;= '20180101' AND OrderDate &lt; '20190101'. DATEDIFF(day, OrderDate, GETDATE()) &lt; 30 becomes OrderDate &gt; DATEADD(day, -30, GETDATE()) - note GETDATE() here is evaluated once, not per row, and OrderDate stays bare. The general pattern: identify the period the date-part comparison is really asking about, then write that period as a &gt;= start AND &lt; end range directly against the column.

### YEAR() extraction forces a scan

**Noncompliant code example**

```sql
CREATE TABLE dbo.Orders
(
    OrderId   INT      NOT NULL PRIMARY KEY,
    OrderDate DATETIME NOT NULL
);
CREATE INDEX IX_Orders_OrderDate ON dbo.Orders(OrderDate);

SELECT OrderId
FROM dbo.Orders
WHERE YEAR(OrderDate) = 2018;
```

YEAR(OrderDate) is computed per row before the comparison, so IX\_Orders\_OrderDate can't be seeked.

**Compliant solution**

```sql
SELECT OrderId
FROM dbo.Orders
WHERE OrderDate >= '20180101' AND OrderDate < '20190101';
```

The same rows, expressed as a literal range against the bare column - the optimizer seeks to 2018-01-01 and scans forward only through the matching range.

### DATEDIFF against "now" forces a scan

**Noncompliant code example**

```sql
CREATE TABLE dbo.Orders
(
    OrderId   INT      NOT NULL PRIMARY KEY,
    OrderDate DATETIME NOT NULL
);
CREATE INDEX IX_Orders_OrderDate ON dbo.Orders(OrderDate);

SELECT OrderId
FROM dbo.Orders
WHERE DATEDIFF(day, OrderDate, GETDATE()) < 30;
```

DATEDIFF(...) is computed per row, wrapping OrderDate and defeating the seek.

**Compliant solution**

```sql
SELECT OrderId
FROM dbo.Orders
WHERE OrderDate > DATEADD(day, -30, GETDATE());
```

GETDATE() and the 30-day offset are evaluated once at compile/execution time, not per row - OrderDate is compared bare against a single computed cutoff, and the optimizer can seek.

## Verified by an automated test

This exact pattern also has a real, checked-in regression fixture in this tool's own test suite:

`tests/SilentScan.Tests/fixtures/tier1/DATE_YEAR_ON_COLUMN_fires.sql`

```sql
-- Source: Kendra Little, "Sneaky SQL Server Performance Problems: The Case of the Computed
-- Column Index" - discusses exactly this shape (WHERE YEAR(col) = ...) forcing a scan, and the
-- indexed-computed-column rewrite this stream's own precision guard already recognizes (see
-- DATE_YEAR_ON_COLUMN_clean.sql).
CREATE TABLE dbo.Orders
(
    OrderId   INT NOT NULL PRIMARY KEY,
    OrderDate DATETIME NOT NULL
);
GO
CREATE INDEX IX_Orders_OrderDate ON dbo.Orders(OrderDate);
GO

SELECT OrderId
FROM dbo.Orders
WHERE YEAR(OrderDate) = 2024;
```

`tests/SilentScan.Tests/fixtures/tier1/DATE_YEAR_ON_COLUMN_clean.sql`

```sql
-- Near-miss sibling of DATE_YEAR_ON_COLUMN_fires.sql, per Kendra Little's own article: an
-- indexed computed column defined as the EXACT SAME YEAR(OrderDate) expression lets the engine
-- substitute the call and seek on it (ComputedColumnMatcher). Must NOT fire.
CREATE TABLE dbo.Orders
(
    OrderId    INT NOT NULL PRIMARY KEY,
    OrderDate  DATETIME NOT NULL,
    OrderYear  AS YEAR(OrderDate)
);
GO
CREATE INDEX IX_Orders_OrderYear ON dbo.Orders(OrderYear);
GO

SELECT OrderId
FROM dbo.Orders
WHERE YEAR(OrderDate) = 2024;
```

---

Generated by `silentscan rules-doc` from RuleCatalog/RuleDocs - do not hand-edit.
