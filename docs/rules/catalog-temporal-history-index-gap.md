---
title: "Temporal History Index Gap - SilentScan rules"
description: "A system-versioned temporal table's CURRENT side carries a nonclustered index with no index on its HISTORY side led by the same key columns in the same order - oracle-confirmed that FOR SYSTEM_TIME AS OF/BETWEEN rewrites to a UNION ALL of the two tables, so a predicate that seeks the current-table branch via this index cannot seek the history-table branch on those columns; history rows are read through another access path (the whole table, or a time-range seek on the period columns) and filtered afterwards."
---

[SilentScan](../index.md) / [All rules](../rules.md) / [Catalog, indexes &amp; settings](../rules.md#catalog)

# Temporal History Index Gap

`silentscan/catalog/temporal-history-index-gap`

A medium-confidence or low-confidence finding of this same rule links here too - only the finding's certainty differs, not the underlying issue.

## Why is this an issue?

A system-versioned temporal table's CURRENT side carries a nonclustered index with no index on its HISTORY side led by the same key columns in the same order - oracle-confirmed that FOR SYSTEM\_TIME AS OF/BETWEEN rewrites to a UNION ALL of the two tables, so a predicate that seeks the current-table branch via this index cannot seek the history-table branch on those columns; history rows are read through another access path (the whole table, or a time-range seek on the period columns) and filtered afterwards. PRIMARY KEY/UNIQUE-constraint indexes are never compared - the engine itself forbids either constraint on a temporal history table. Fires when history without matching index. Never fires when history with matching index.

A system-versioned temporal table's `FOR SYSTEM_TIME AS OF`/`BETWEEN`/... query rewrites, under the hood, to a `UNION ALL` (a Concatenation operator in the plan) of the CURRENT table and its HISTORY table - a fact this tool oracle-confirmed directly against a real engine (5,000 current-table rows, 2,500 history-table rows, statistics updated with `FULLSCAN` on both). When a nonclustered index exists on the current side but no index led by the same key columns exists on the history side, a sargable predicate that correctly seeks the current-table branch via its own index cannot seek the history-table branch on those columns (a full scan for ALL, a period-range seek with a residual filter for AS OF) - the other half of the same oracle probe confirmed both branches seek cleanly once a matching index is added to the history side.

"Structurally matching" is an oracle-decided criterion, not an assumed one: the history index must carry IDENTICAL key columns in the SAME ORDER (ordinal, case-insensitive) - included columns and uniqueness are ignored, since neither affects seek-vs-scan, only covering-ness/cost. Key-column order is deliberately treated as significant even though a second oracle probe found one case where a reversed key order still produced a seek on both branches (a predicate supplying an equality value for every key column) - order- sensitivity is the conservative, structurally-safe reading, since a reversed-order history index is not guaranteed to rescue the common case of a predicate that only supplies the current index's own leading column(s).

`PRIMARY KEY`/`UNIQUE`-constraint indexes on the current side are never compared against the history side at all - not a scope gap, but a structural impossibility this tool confirmed directly: SQL Server outright refuses `ALTER TABLE ... ADD CONSTRAINT PRIMARY KEY`/`UNIQUE` against a temporal history table, so a valid history table can never carry either, by construction. Filtered, columnstore, and disabled indexes are excluded on both sides for the same "genuinely seekable" reason this tool applies elsewhere.

## How can I fix it?

Create a nonclustered index led by the same key columns (same key columns, same order) on the HISTORY table to mirror the one on the CURRENT table.

### A current-table index with no matching index on the history table

**Noncompliant code example**

```sql
CREATE TABLE dbo.Widget
(
    Id   INT NOT NULL PRIMARY KEY,
    Code VARCHAR(20) NOT NULL,
    ValidFrom DATETIME2 GENERATED ALWAYS AS ROW START,
    ValidTo   DATETIME2 GENERATED ALWAYS AS ROW END,
    PERIOD FOR SYSTEM_TIME (ValidFrom, ValidTo)
)
WITH (SYSTEM_VERSIONING = ON (HISTORY_TABLE = dbo.WidgetHistory));
CREATE NONCLUSTERED INDEX IX_Widget_Code ON dbo.Widget (Code);

SELECT * FROM dbo.Widget FOR SYSTEM_TIME BETWEEN '2024-01-01' AND '2024-12-31'
WHERE Code = 'ABC';
```

IX\_Widget\_Code lets the current-table branch of this query seek, but dbo.WidgetHistory carries no matching index on Code - the history-table branch of the same UNION ALL rewrite falls back to a full Clustered Index Scan.

**Compliant solution**

```sql
CREATE NONCLUSTERED INDEX IX_WidgetHistory_Code ON dbo.WidgetHistory (Code);
```

With a matching index (same key column, same order) on the history table, both branches of the FOR SYSTEM\_TIME rewrite seek instead of one of them scanning.

---

Generated by `silentscan rules-doc` from RuleCatalog/RuleDocs - do not hand-edit.
