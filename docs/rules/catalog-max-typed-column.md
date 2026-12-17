---
title: "Max Typed Column - SilentScan rules"
description: "A string/binary column is declared MAX-typed, or a column is declared the native json type - it can never be an index key column at all, so a predicate, join, grouping or ordering that reads it can never seek. json is grouped with the MAX-typed columns rather than the legacy large-object types because it shares their exact indexability profile - oracle-confirmed a json column is rejected as a key column (Msg 1919) but accepted as a nonclustered index's INCLUDE column, the same as VARCHAR(MAX)/NVARCHAR(MAX)/VARBINARY(MAX) and unlike TEXT/NTEXT/IMAGE."
---

[SilentScan](../index.md) / [All rules](../rules.md) / [Catalog, indexes &amp; settings](../rules.md#catalog)

# Max Typed Column

`silentscan/catalog/max-typed-column`

A medium-confidence or low-confidence finding of this same rule links here too - only the finding's certainty differs, not the underlying issue.

## Why is this an issue?

A string/binary column is declared MAX-typed, or a column is declared the native json type - it can never be an index key column at all, so a predicate, join, grouping or ordering that reads it can never seek. json is grouped with the MAX-typed columns rather than the legacy large-object types because it shares their exact indexability profile - oracle-confirmed a json column is rejected as a key column (Msg 1919) but accepted as a nonclustered index's INCLUDE column, the same as VARCHAR(MAX)/NVARCHAR(MAX)/VARBINARY(MAX) and unlike TEXT/NTEXT/IMAGE. Catalog-only structural fact. Fires when max typed column in a predicate. Never fires when bounded column in a predicate; the column is read only inside a function or other expression, which could not seek whatever its type; no module filters, joins, groups or orders by the column.

`VARCHAR(MAX)`, `NVARCHAR(MAX)`, and `VARBINARY(MAX)` aren't just "a very large length" - they're a structurally different storage class from their bounded counterparts, and that difference has a hard consequence the optimizer can't work around: a MAX-typed column can never be a key column in any index at all. SQL Server's index key is limited to 900 bytes for a nonclustered index (1,700 bytes if the index is unique and includes only bounded columns) - a limit rooted in the B-tree page size - and a MAX type's actual data is typically stored off-row once it exceeds the in-row threshold, which makes it structurally ineligible to serve as a key regardless of how short the values stored in it happen to be in practice. A column declared VARCHAR(MAX) that in every row actually holds a 12-character code is still permanently barred from being an index key, because the engine goes by the declared type, not the observed data.

The practical consequence is that any predicate or join on a MAX-typed column can never seek, full stop - not "can seek if the right index exists," but structurally cannot, because no index can exist with this column as a key. This is a purely catalog-derived structural fact (the column's declared type, read straight from `sys.columns`), true the moment the column is declared this way, independent of any query - the finding exists to flag that ceiling before someone spends time trying to index their way out of a slow predicate against a column that was never eligible to be seekable in the first place.

SQL Server 2025's native `json` type shares this exact profile even though it isn't declared with a `(MAX)` length at all: oracle-confirmed a `json` column is rejected as an index key column (Msg 1919) but accepted as a nonclustered index's `INCLUDE` column - the same split as `VARCHAR(MAX)`/`NVARCHAR(MAX)`/`VARBINARY(MAX)`, and unlike `TEXT`/`NTEXT`/ `IMAGE`, which can't even be an `INCLUDE` column. `json` is grouped with the MAX-typed columns here on that basis.

## How can I fix it?

### A short, frequently-filtered code column declared MAX-typed

**Noncompliant code example**

```sql
CREATE TABLE dbo.Products
(
    ProductId  INT             NOT NULL PRIMARY KEY,
    SkuCode    VARCHAR(MAX)    NOT NULL
);
-- Every SkuCode value is actually 8-12 characters, but no index can ever be
-- built with SkuCode as a key column - MAX types can't be index keys at all.

SELECT ProductId FROM dbo.Products WHERE SkuCode = 'SKU-001234';
```

SkuCode's actual content is short, but its declared type is VARCHAR(MAX) - the engine goes by the declared type, so no index can ever have SkuCode as a key column, and this predicate can never seek regardless of how it's written.

**Compliant solution**

```sql
CREATE TABLE dbo.Products
(
    ProductId  INT           NOT NULL PRIMARY KEY,
    SkuCode    VARCHAR(20)    NOT NULL
);
CREATE INDEX IX_Products_SkuCode ON dbo.Products(SkuCode);

SELECT ProductId FROM dbo.Products WHERE SkuCode = 'SKU-001234';
```

With a bounded length that actually reflects the real data, SkuCode is eligible to be an index key, and IX\_Products\_SkuCode makes this predicate seekable. Genuinely unbounded content that's never filtered or joined on directly - a document body, say - is correctly left MAX-typed; this finding is purely informational in that case.

---

Generated by `silentscan rules-doc` from RuleCatalog/RuleDocs - do not hand-edit.
