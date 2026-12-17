---
title: "Later Key Predicates Residual - SilentScan rules"
description: "A seek on a composite index stops at the first key column that cannot extend it, and the predicates on the later key columns then appear as residual predicates in the executed plan, checked against every row the seek reads instead of narrowing the seek (confirmed in executed plans on SQL Server 2022 and 2025)."
---

[SilentScan](../index.md) / [All rules](../rules.md) / [Sargability &amp; index shape](../rules.md#sargability)

# Later Key Predicates Residual

`silentscan/index-shape/later-key-predicates-residual`

A medium-confidence or low-confidence finding of this same rule links here too - only the finding's certainty differs, not the underlying issue.

## Why is this an issue?

A seek on a composite index stops at the first key column that cannot extend it, and the predicates on the later key columns then appear as residual predicates in the executed plan, checked against every row the seek reads instead of narrowing the seek (confirmed in executed plans on SQL Server 2022 and 2025). Reported only when the index holds every column the statement reads and no other index on the table seeks as many of the key columns. Fires when a key column stored in the opposite sort direction follows a key column matched with a list of several distinct values (IN, or OR of equalities on that column), so the seek stops before it; a key column matched with a range (a comparison, BETWEEN, IS NOT NULL on a nullable column, or LIKE with a literal that starts with a letter or digit) is followed by a later key column matched with an equality, IS NULL or a list, which the seek cannot reach. Never fires when an IN list whose COLLATE differs from the column converts the column, which is not a seek on that key column; the column before the opposite-direction column is matched with one value, which keeps the seek going; the list of literals repeats one value, which the engine reduces to a single value; every key column after the list is stored in the same sort direction; the equality predicate (= or IS NULL on a nullable column) sits on a key column before the range column; another index on the table seeks as many of the key columns, so the plan has a seek that reaches them; the lists multiply to more than 64 combinations, where the engine ends the seek whatever the key order or sort directions.

A seek on a composite index walks the key columns in order and stops at the first column that cannot extend it. The predicates on the key columns after that point are not used to narrow the seek: they appear as residual predicates in the plan and are checked against every row the seek reads. Two shapes end the seek early. A key column stored in the opposite sort direction after a column matched with a list of several values (IN, or OR of equalities) ends it, and any equality or list predicate on a key column after a range column ends it. The statement still returns the right rows, but it reads every row in the range the seek covers instead of only the rows that satisfy the later predicates. This only fires when the index holds every column the statement reads and no other index on the table seeks as many of the key columns; lists that multiply to more than 64 combinations end the seek whatever the key order, so they are not reported.

## How can I fix it?

Create the index with every key column in one sort direction, or put the equality and list columns before the range column in the key order, so the seek reaches the later predicates.

### A descending key column after a list of values

**Noncompliant code example**

```sql
CREATE TABLE dbo.Orders (OrderId INT NOT NULL PRIMARY KEY, CustomerId INT NOT NULL, OrderDate DATE NOT NULL);
CREATE INDEX IX_Orders_Customer_Date ON dbo.Orders (CustomerId ASC, OrderDate DESC);

SELECT OrderId
FROM dbo.Orders
WHERE CustomerId IN (10, 20) AND OrderDate >= '2024-01-01';
```

CustomerId is matched with two values and OrderDate is stored in the opposite direction, so the seek stops after CustomerId and the predicate on OrderDate becomes a residual predicate checked against every row of both customers.

**Compliant solution**

```sql
CREATE INDEX IX_Orders_Customer_Date_Ascending ON dbo.Orders (CustomerId, OrderDate);

SELECT OrderId
FROM dbo.Orders
WHERE CustomerId IN (10, 20) AND OrderDate >= '2024-01-01';
```

With both key columns ascending, the seek reaches OrderDate under each customer.

### An equality on a key column after a range column

**Noncompliant code example**

```sql
CREATE TABLE dbo.Events (EventId INT NOT NULL PRIMARY KEY, EventTime DATETIME2(3) NOT NULL, Kind INT NOT NULL);
CREATE INDEX IX_Events_Time_Kind ON dbo.Events (EventTime, Kind);

SELECT EventId
FROM dbo.Events
WHERE EventTime >= '2024-01-01' AND Kind = 3;
```

The range on EventTime ends the seek, so the equality on Kind is a residual predicate checked against every event since the start date.

**Compliant solution**

```sql
CREATE INDEX IX_Events_Kind_Time ON dbo.Events (Kind, EventTime);

SELECT EventId
FROM dbo.Events
WHERE EventTime >= '2024-01-01' AND Kind = 3;
```

With the equality column first, the seek narrows to Kind = 3 and then to the start date.

---

Generated by `silentscan rules-doc` from RuleCatalog/RuleDocs - do not hand-edit.
