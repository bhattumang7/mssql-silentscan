---
title: "Or Across Columns With Outer Reference - SilentScan rules"
description: "An OR whose arms compare different columns of one base table, at least one arm reading a column of another table, sits at the top level of a JOIN ... ON, of the WHERE of a CROSS APPLY subquery, or of the WHERE of a correlated EXISTS subquery, and every arm column leads an index."
---

[SilentScan](../index.md) / [All rules](../rules.md) / [Silently wrong results](../rules.md#wrong-results)

# Or Across Columns With Outer Reference

`silentscan/join/or-across-columns-with-outer-reference`

A medium-confidence or low-confidence finding of this same rule links here too - only the finding's certainty differs, not the underlying issue.

## Why is this an issue?

An OR whose arms compare different columns of one base table, at least one arm reading a column of another table, sits at the top level of a JOIN ... ON, of the WHERE of a CROSS APPLY subquery, or of the WHERE of a correlated EXISTS subquery, and every arm column leads an index. Confirmed in real plans on SQL Server 2022 and 2025 at compatibility levels 130 through 170: the optimizer does not combine one index seek per arm when the OR reads another table. It reads the whole table with a scan under a Table Spool and re-tests the OR for every outer row, while the same query with a FORCESEEK hint, or rewritten as a UNION of one join per arm, seeks each arm's index. Fires when the OR is a top-level conjunct of a JOIN ... ON and compares different indexed columns of one table with columns of another; the OR is a top-level conjunct of the WHERE of a plain CROSS APPLY subquery over one table; the OR is a top-level conjunct of the WHERE of a plain correlated EXISTS subquery over one table, itself a top-level conjunct of its WHERE. Never fires when every arm tests the same column, or the arms are an IN list, so the engine seeks one range per value; no arm reads a column of another table, so the engine unions one seek per arm; an arm column is not the leading key of an enabled, unfiltered index, so a scan is unavoidable; an arm compares its column with a value of a type that forces a conversion of the column, so that arm cannot seek; the subquery sits under NOT EXISTS, which the engine plans as an anti join with one seek per arm; the EXISTS is not a top-level conjunct of its WHERE, or each arm is its own EXISTS; OUTER APPLY keeps its seek per arm; the APPLY subquery carries TOP, DISTINCT, an aggregate or an ORDER BY, which changes the plan shape; the table is the preserved side of an outer join, which is always read as the outer input; another conjunct of the same predicate constrains a leading index key of the table, or joins it to another table, so the OR is only a residual; the table already carries a FORCESEEK, FORCESCAN or INDEX hint; the arms are already split into one join per column combined with UNION. Applies only at database compatibility level 130 or higher.

A condition such as `i.BillingAccountId = o.BillingAccountId OR i.ShippingAccountId = o.ShippingAccountId` asks for the rows of one table that match on either of two columns, and each of those columns can lead its own index. When the OR is uncorrelated, or when every arm tests the same column, SQL Server turns it into one index seek per arm. When at least one arm reads a column of another table, a real plan on SQL Server 2022 and 2025, at every compatibility level from 130 up, does not: it reads the whole table with a scan under a Table Spool and re-tests the OR for every row of the other input, even though both columns have an index.

The shape is a top-level OR in a JOIN ... ON, in the WHERE of a plain CROSS APPLY subquery, or in the WHERE of a plain correlated EXISTS subquery. The same condition inside NOT EXISTS or OUTER APPLY, with `EXISTS (...) OR EXISTS (...)`, or with a FORCESEEK hint on the table, seeks each index. The finding is silent when an arm column has no index of its own to lead, when an arm needs a conversion of its column, when no arm reads another table, when another condition on the table already narrows it by a leading index key, or when every arm compares with the same indexed column of the other table, because the engine can then read the first table once and seek the other one instead.

A small table can be cheaper to scan than to seek twice, so the finding states what the plan does, not that the query is slow.

## How can I fix it?

Write one join, or one EXISTS, for each column and combine the results with UNION (rows that match on both columns are returned once), or OR the EXISTS predicates together. When the query has to keep its shape, a `WITH (FORCESEEK)` hint on the inner table makes the engine seek each index.

### A join that matches on either of two column pairs

**Noncompliant code example**

```sql
CREATE TABLE dbo.Orders (OrderId INT NOT NULL PRIMARY KEY, BillingAccountId INT NOT NULL, ShippingAccountId INT NOT NULL);
CREATE TABLE dbo.Invoices (InvoiceId INT NOT NULL PRIMARY KEY, BillingAccountId INT NOT NULL, ShippingAccountId INT NOT NULL);
CREATE INDEX IX_Invoices_Billing ON dbo.Invoices (BillingAccountId);
CREATE INDEX IX_Invoices_Shipping ON dbo.Invoices (ShippingAccountId);

SELECT o.OrderId, i.InvoiceId
FROM dbo.Orders AS o
JOIN dbo.Invoices AS i ON i.BillingAccountId = o.BillingAccountId OR i.ShippingAccountId = o.ShippingAccountId;
```

BillingAccountId and ShippingAccountId each lead an index on dbo.Invoices, but the OR reads dbo.Orders, so the plan scans dbo.Invoices under a Table Spool for every order instead of seeking IX\_Invoices\_Billing and IX\_Invoices\_Shipping.

**Compliant solution**

```sql
CREATE TABLE dbo.Orders (OrderId INT NOT NULL PRIMARY KEY, BillingAccountId INT NOT NULL, ShippingAccountId INT NOT NULL);
CREATE TABLE dbo.Invoices (InvoiceId INT NOT NULL PRIMARY KEY, BillingAccountId INT NOT NULL, ShippingAccountId INT NOT NULL);
CREATE INDEX IX_Invoices_Billing ON dbo.Invoices (BillingAccountId);
CREATE INDEX IX_Invoices_Shipping ON dbo.Invoices (ShippingAccountId);

SELECT o.OrderId, i.InvoiceId
FROM dbo.Orders AS o
JOIN dbo.Invoices AS i ON i.BillingAccountId = o.BillingAccountId
UNION
SELECT o.OrderId, i.InvoiceId
FROM dbo.Orders AS o
JOIN dbo.Invoices AS i ON i.ShippingAccountId = o.ShippingAccountId;
```

Each branch compares one column, so each branch seeks its own index; UNION returns a pair that matches on both columns once.

---

Generated by `silentscan rules-doc` from RuleCatalog/RuleDocs - do not hand-edit.
