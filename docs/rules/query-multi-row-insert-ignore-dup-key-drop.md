---
title: "Multi Row Insert IGNORE_DUP_KEY Drop - SilentScan rules"
description: "A multi-row INSERT ... VALUES, an INSERT ... SELECT over a row source, or an INSERT ... EXEC without an OUTPUT clause targets a table with a UNIQUE index built WITH (IGNORE_DUP_KEY = ON) - oracle-confirmed a duplicate-key row is skipped with only an informational message (no error, no exception) while the rest of the batch commits; an UPDATE creating the same duplicate still raises a real error regardless of this option."
---

[SilentScan](../index.md) / [All rules](../rules.md) / [Query anti-patterns](../rules.md#query-patterns)

# Multi Row Insert IGNORE\_DUP\_KEY Drop

`silentscan/query/multi-row-insert-ignore-dup-key-drop`

A medium-confidence or low-confidence finding of this same rule links here too - only the finding's certainty differs, not the underlying issue.

## Why is this an issue?

A multi-row INSERT ... VALUES, an INSERT ... SELECT over a row source, or an INSERT ... EXEC without an OUTPUT clause targets a table with a UNIQUE index built WITH (IGNORE\_DUP\_KEY = ON) - oracle-confirmed a duplicate-key row is skipped with only an informational message (no error, no exception) while the rest of the batch commits; an UPDATE creating the same duplicate still raises a real error regardless of this option. Fires when a multi-row INSERT targets a table whose unique index has IGNORE\_DUP\_KEY = ON; an INSERT ... SELECT over a row source targets a table whose unique index has IGNORE\_DUP\_KEY = ON; an INSERT ... EXEC targets a table whose unique index has IGNORE\_DUP\_KEY = ON. Never fires when the INSERT supplies a single row; the unique index does not have IGNORE\_DUP\_KEY = ON; the SELECT filters out existing keys with NOT EXISTS, NOT IN, IS NULL or EXCEPT; the INSERT has an OUTPUT clause that returns the rows actually inserted; the SELECT has no FROM, so it supplies a single row.

IGNORE\_DUP\_KEY is an index option (CREATE UNIQUE INDEX ... WITH (IGNORE\_DUP\_KEY = ON), or a later ALTER INDEX ... REBUILD WITH the same option) that changes what happens when an INSERT would violate the index's own uniqueness. The offending row is skipped with an informational message instead of failing the statement - for a single-row INSERT just as for a batch.

The same skip applies to INSERT ... SELECT and INSERT ... EXEC; the rule reports those too, except when the SELECT filters keys with NOT EXISTS, NOT IN, EXCEPT or an IS NULL anti join, when the statement has an OUTPUT clause, or when the SELECT has no FROM.

The loss is easiest to miss on a multi-row INSERT ... VALUES statement: if any one of the rows in the batch collides with an existing key value, or with an earlier row in the same batch, that single row is silently skipped - no error, no exception, nothing a TRY/CATCH block would ever see. SQL Server reports only an informational message ("Duplicate key was ignored") and continues committing every other row in the batch. @@ROWCOUNT after the statement reflects only the rows that were actually inserted, which is smaller than the number of row constructors the statement text names - but nothing forces a caller to check that.

This is a genuinely useful mechanism for a bulk-load script that expects some rows to already exist and wants the rest to succeed regardless. It's also a silent-data-loss trap for any other INSERT that assumes every row it names actually lands: application code inserting a batch of records has no signal that one was dropped unless it explicitly compares @@ROWCOUNT to the number of rows it sent.

An UPDATE that would create the identical duplicate key is not affected by this option at all - it still raises a real, uncaught-by-default error ("Cannot insert duplicate key row..."). The silent-skip behavior is specific to INSERT.

## How can I fix it?

If IGNORE\_DUP\_KEY's silent-skip behavior is genuinely intended (a bulk load that's supposed to tolerate re-inserting rows that already exist), check @@ROWCOUNT against the number of rows the statement named and handle the difference explicitly, rather than assuming every row landed. If the silent skip isn't intended, remove IGNORE\_DUP\_KEY from the index so a duplicate key raises a real, catchable error.

### A multi-row INSERT into a table with an IGNORE\_DUP\_KEY unique index

**Noncompliant code example**

```sql
CREATE TABLE dbo.Coupons (Code VARCHAR(20) NOT NULL, DiscountPercent INT NOT NULL);
CREATE UNIQUE NONCLUSTERED INDEX UX_Coupons_Code ON dbo.Coupons(Code) WITH (IGNORE_DUP_KEY = ON);

INSERT INTO dbo.Coupons (Code, DiscountPercent)
VALUES ('SAVE10', 10), ('SAVE20', 20), ('SAVE10', 15);
-- 'SAVE10' appears twice: one of the two rows is dropped, no error,
-- and the statement reports success with only 2 of the 3 named rows inserted.
```

One of the two 'SAVE10' rows is dropped, and which one is not guaranteed ("Duplicate key was ignored") - the statement succeeds, and nothing signals that only 2 of the 3 rows were actually written unless the caller checks @@ROWCOUNT.

**Compliant solution**

```sql
INSERT INTO dbo.Coupons (Code, DiscountPercent)
VALUES ('SAVE10', 10), ('SAVE20', 20), ('SAVE10', 15);
IF @@ROWCOUNT <> 3
BEGIN
    THROW 51000, 'One or more coupon codes were duplicates and were not inserted.', 1;
END
```

Comparing @@ROWCOUNT to the number of rows the statement named turns the silent skip into a real, catchable signal instead of an invisible partial write.

---

Generated by `silentscan rules-doc` from RuleCatalog/RuleDocs - do not hand-edit.
