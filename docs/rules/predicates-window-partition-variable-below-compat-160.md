---
title: "Window Partition Variable Below Compat 160 - SilentScan rules"
description: "A derived table or common table expression numbers or ranks rows with window functions that all PARTITION BY a column of one table, the outer query filters that column with a variable or parameter, the column leads an index, and the effective compatibility level is below 160."
---

[SilentScan](../index.md) / [All rules](../rules.md) / [Predicates &amp; parameters](../rules.md#predicates)

# Window Partition Variable Below Compat 160

`silentscan/predicates/window-partition-variable-below-compat-160`

A medium-confidence or low-confidence finding of this same rule links here too - only the finding's certainty differs, not the underlying issue.

## Why is this an issue?

A derived table or common table expression numbers or ranks rows with window functions that all PARTITION BY a column of one table, the outer query filters that column with a variable or parameter, the column leads an index, and the effective compatibility level is below 160. Confirmed in real plans on SQL Server 2022 and 2025: at those levels the optimizer pushes a literal filter on the partition column below the window function and seeks the index, but a variable or parameter filter stays above it, so the table is read without that seek and every row is numbered before the filter applies. At compatibility level 160 or higher, with the optimizer hotfixes enabled (QUERY\_OPTIMIZER\_HOTFIXES, ENABLE\_QUERY\_OPTIMIZER\_HOTFIXES or QUERYTRACEON 4199), or with OPTION (RECOMPILE), the same variable filter is pushed down and seeks. Fires when an outer equality filter compares a variable or parameter with a column that every window function of the derived table or CTE partitions by, while the effective compatibility level is below 160. Never fires when the outer filter compares the column with a literal, which the optimizer pushes below the window function; the effective compatibility level, including a QUERY\_OPTIMIZER\_COMPATIBILITY\_LEVEL hint, is 160 or higher; the filtered column is not a PARTITION BY column of every window function, so the filter cannot move below them at any level; statement with option recompile; the QUERY\_OPTIMIZER\_HOTFIXES database scoped configuration is ON, or the statement enables the hotfixes with USE HINT ENABLE\_QUERY\_OPTIMIZER\_HOTFIXES or QUERYTRACEON 4199, which makes the optimizer drop variables from the pushdown set exactly as level 160 does; the partition column does not lead an enabled, unfiltered index, so there is no seek to lose; the table carries a FORCESCAN, FORCESEEK or INDEX hint, inline or through a TABLE HINT query option that names it, which decides whether the index is read by a seek; hints that leave the access path alone, such as NOLOCK, do not silence the rule.

A common way to pick one row per group is a derived table or CTE that numbers the rows with `ROW_NUMBER() OVER (PARTITION BY AccountId ORDER BY ...)`, with an outer query that filters on `AccountId`. A filter on a partition column can be applied before the numbering, because it only removes whole groups, so a well-behaved optimizer seeks the index on `AccountId` and numbers only the rows it finds.

Below database compatibility level 160 that only happens for a literal. When the filter compares the column with a variable or a procedure parameter, real plans on SQL Server 2022 and 2025 keep the filter above the window function: the table is read without a seek on the column and every row is numbered before the filter throws most of them away. At level 160 or higher, with the optimizer hotfixes enabled, or with OPTION (RECOMPILE), the same filter reaches the index.

The finding is silent when the filter uses a literal, when the compatibility level (or a QUERY\_OPTIMIZER\_COMPATIBILITY\_LEVEL hint) is 160 or higher, when the QUERY\_OPTIMIZER\_HOTFIXES database scoped configuration is ON or the statement enables the hotfixes with USE HINT('ENABLE\_QUERY\_OPTIMIZER\_HOTFIXES') or QUERYTRACEON 4199, when the filtered column is not a PARTITION BY column of every window function, when the statement has OPTION (RECOMPILE), and when the column does not lead an index.

## How can I fix it?

Raise the database compatibility level to 160 or higher, turn on the QUERY\_OPTIMIZER\_HOTFIXES database scoped configuration or add `OPTION (USE HINT('ENABLE_QUERY_OPTIMIZER_HOTFIXES'))`, add `OPTION (RECOMPILE)` or `OPTION (USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_160'))` to the statement, or repeat the filter on the partition column inside the derived table or CTE so the rows are removed before they are numbered.

### A parameter filter on the PARTITION BY column of a numbered derived table

**Noncompliant code example**

```sql
ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 140;

CREATE TABLE dbo.Events (EventId INT NOT NULL PRIMARY KEY, AccountId INT NOT NULL, HappenedAt DATETIME2 NOT NULL);
CREATE INDEX IX_Events_Account ON dbo.Events (AccountId);
GO
CREATE PROCEDURE dbo.LatestEvent @AccountId INT
AS
SELECT numbered.EventId
FROM (SELECT EventId, AccountId, ROW_NUMBER() OVER (PARTITION BY AccountId ORDER BY HappenedAt DESC) AS Position FROM dbo.Events) AS numbered
WHERE numbered.AccountId = @AccountId AND numbered.Position = 1;
```

At a compatibility level below 160 the filter on @AccountId is applied after the window function, so dbo.Events is read without a seek on IX\_Events\_Account.

**Compliant solution**

```sql
ALTER DATABASE CURRENT SET COMPATIBILITY_LEVEL = 140;

CREATE TABLE dbo.Events (EventId INT NOT NULL PRIMARY KEY, AccountId INT NOT NULL, HappenedAt DATETIME2 NOT NULL);
CREATE INDEX IX_Events_Account ON dbo.Events (AccountId);
GO
CREATE PROCEDURE dbo.LatestEvent @AccountId INT
AS
SELECT numbered.EventId
FROM (SELECT EventId, AccountId, ROW_NUMBER() OVER (PARTITION BY AccountId ORDER BY HappenedAt DESC) AS Position FROM dbo.Events WHERE AccountId = @AccountId) AS numbered
WHERE numbered.Position = 1;
```

The filter sits inside the derived table, so only the rows of one account are read and numbered.

---

Generated by `silentscan rules-doc` from RuleCatalog/RuleDocs - do not hand-edit.
