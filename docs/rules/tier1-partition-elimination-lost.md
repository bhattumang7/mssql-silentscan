---
title: "Partition Elimination Lost - SilentScan rules"
description: "A predicate on a partitioned table compares the partitioning column only through a function, arithmetic or a CAST or CONVERT - the engine narrows the partitions to read only from a comparison of the bare column with a value, so the executed plan reads every partition (all partitions accessed, as a scan or as one seek per partition) where the bare column would read only the partitions the value or range falls in."
---

[SilentScan](../index.md) / [All rules](../rules.md) / [Sargability &amp; index shape](../rules.md#sargability)

# Partition Elimination Lost

`silentscan/tier1/partition-elimination-lost`

A medium-confidence or low-confidence finding of this same rule links here too - only the finding's certainty differs, not the underlying issue.

## Why is this an issue?

A predicate on a partitioned table compares the partitioning column only through a function, arithmetic or a CAST or CONVERT - the engine narrows the partitions to read only from a comparison of the bare column with a value, so the executed plan reads every partition (all partitions accessed, as a scan or as one seek per partition) where the bare column would read only the partitions the value or range falls in. A conversion the engine can seek through, such as CAST to BIGINT, still reads every partition, and so does a bare column that the type of the value it is compared with converts implicitly, such as an INT column compared with a BIGINT, DECIMAL or DATETIME2 variable, or an OR whose branches all compare the column when some branch wraps it (oracle-confirmed on SQL Server 2022 and 2025). Fires when a join wraps one partitioning column and a filter on the other side would narrow it through the bare column; a function wraps the partitioning column in a comparison with a value; arithmetic on the partitioning column is compared with a value; a date function wraps the partitioning column in a comparison with a value; a CAST or CONVERT wraps the partitioning column in a comparison with a value; the bare partitioning column is compared with a variable, parameter or CAST of a type with higher precedence, so the engine converts the column; every branch of an OR compares the partitioning column and a branch wraps it, so the OR narrows nothing. Never fires when the join has no filter, so no partition can be skipped; the join also compares the bare partitioning column; the filter on the other side never narrows partitions; another predicate compares the bare partitioning column, so the partitions are already narrowed; a not-equal comparison never narrows the partitions, wrapped or not; the wrapped comparison is one branch of an OR, which does not narrow the partitions with the column bare either; the wrapped column is compared with another column, not a value; a negated comparison never narrows the partitions; the wrapped column is not the column the table is partitioned on; the table has a single partition; another predicate compares the bare partitioning column without converting it, so the partitions are already narrowed; the other side is converted to the column's own type, so the column stays bare; the branches of the OR wrap the column differently, so one rewrite does not narrow the partitions.

A partitioned table is split into partitions by the value of one column, and the point of the split is that a query for a month, a customer range or a key can read only the partitions that hold those values. SQL Server decides which partitions to read from the comparison of the bare partitioning column with a value: equality, a range, BETWEEN or an IN list. When the column is wrapped in a function, arithmetic or a CAST or CONVERT, the engine no longer relates the comparison to the partition boundaries, and the executed plan reads every partition - as a scan over all of them, or as one seek in each partition. The plan shows all partitions accessed where the bare column would show one or two.

The loss is silent: the query returns the same rows, an index on the column may even still be used, and the cost grows with the whole table instead of with the slice that was asked for. A conversion that the engine can seek through, such as CAST(column AS BIGINT), still reads every partition.

## How can I fix it?

Compare the bare partitioning column with a value or a range. YEAR(OrderDate) = 2020 becomes OrderDate &gt;= '20200101' AND OrderDate &lt; '20210101', and OrderDate + 0 = @d becomes OrderDate = @d. Where a conversion is needed, convert the value on the other side of the comparison to the column's type instead of converting the column.

### A date function on the partitioning column reads every partition

**Noncompliant code example**

```sql
CREATE PARTITION FUNCTION pf_order_year (DATETIME) AS RANGE RIGHT FOR VALUES ('20200101', '20210101', '20220101');
GO
CREATE PARTITION SCHEME ps_order_year AS PARTITION pf_order_year ALL TO ([PRIMARY]);
GO
CREATE TABLE dbo.Orders
(
    OrderId   INT      NOT NULL,
    OrderDate DATETIME NOT NULL
) ON ps_order_year (OrderDate);
CREATE CLUSTERED INDEX CX_Orders ON dbo.Orders (OrderDate) ON ps_order_year (OrderDate);
GO
SELECT OrderId
FROM dbo.Orders
WHERE YEAR(OrderDate) = 2021;
```

YEAR(OrderDate) hides the partitioning column from the comparison, so all four partitions are read.

**Compliant solution**

```sql
SELECT OrderId
FROM dbo.Orders
WHERE OrderDate >= '20210101' AND OrderDate < '20220101';
```

The bare column is compared with a range, so only the partition that holds 2021 is read.

### Arithmetic on the partitioning column reads every partition

**Noncompliant code example**

```sql
CREATE PARTITION FUNCTION pf_tenant (INT) AS RANGE RIGHT FOR VALUES (1000, 2000, 3000);
GO
CREATE PARTITION SCHEME ps_tenant AS PARTITION pf_tenant ALL TO ([PRIMARY]);
GO
CREATE TABLE dbo.Events
(
    TenantId INT NOT NULL,
    Payload  INT NOT NULL
) ON ps_tenant (TenantId);
CREATE CLUSTERED INDEX CX_Events ON dbo.Events (TenantId) ON ps_tenant (TenantId);
GO
SELECT Payload
FROM dbo.Events
WHERE TenantId + 0 = 1500;
```

TenantId + 0 is not the bare partitioning column, so all four partitions are read.

**Compliant solution**

```sql
SELECT Payload
FROM dbo.Events
WHERE TenantId = 1500;
```

The bare column is compared with the value, so only the partition that holds 1500 is read.

### A higher-precedence variable converts the partitioning column and reads every partition

**Noncompliant code example**

```sql
CREATE PARTITION FUNCTION pf_account (INT) AS RANGE RIGHT FOR VALUES (1000, 2000, 3000);
GO
CREATE PARTITION SCHEME ps_account AS PARTITION pf_account ALL TO ([PRIMARY]);
GO
CREATE TABLE dbo.Accounts
(
    AccountId INT NOT NULL,
    Balance   INT NOT NULL
) ON ps_account (AccountId);
CREATE CLUSTERED INDEX CX_Accounts ON dbo.Accounts (AccountId) ON ps_account (AccountId);
GO
DECLARE @id BIGINT = 1500;
SELECT Balance
FROM dbo.Accounts
WHERE AccountId = @id;
```

BIGINT outranks INT, so the engine converts AccountId to BIGINT and no longer relates the comparison to the partition boundaries; all four partitions are read.

**Compliant solution**

```sql
DECLARE @id INT = 1500;
SELECT Balance
FROM dbo.Accounts
WHERE AccountId = @id;
```

The variable has the column's own type, so the column stays bare and only the partition that holds 1500 is read.

---

Generated by `silentscan rules-doc` from RuleCatalog/RuleDocs - do not hand-edit.
