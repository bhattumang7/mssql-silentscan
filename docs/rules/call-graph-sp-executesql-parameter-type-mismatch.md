---
title: "sp_executesql Parameter Type Mismatch - SilentScan rules"
description: "An EXEC sp_executesql call site declares a parameter's type in its own literal parameter-definition string and binds a caller-side variable to it whose declared type risks silent data loss against that declared type - the same assignment-shaped conversion as a static EXEC call's argument mismatch, but resolved from the parameter-definition string sp_executesql itself parses at the call site rather than from a catalog-declared procedure signature."
---

[SilentScan](../index.md) / [All rules](../rules.md) / [Triggers &amp; cross-module calls](../rules.md#cross-module)

# sp\_executesql Parameter Type Mismatch

`silentscan/call-graph/sp-executesql-parameter-type-mismatch`

A medium-confidence or low-confidence finding of this same rule links here too - only the finding's certainty differs, not the underlying issue.

## Why is this an issue?

An EXEC sp\_executesql call site declares a parameter's type in its own literal parameter-definition string and binds a caller-side variable to it whose declared type risks silent data loss against that declared type - the same assignment-shaped conversion as a static EXEC call's argument mismatch, but resolved from the parameter-definition string sp\_executesql itself parses at the call site rather than from a catalog-declared procedure signature. Fires when argument longer than the declared parameter; a literal default in the parameter-definition string is longer than the declared parameter and the call omits the argument, so the engine silently narrows the default to the declared type. Never fires when argument fits the declared parameter; the literal default fits the declared parameter.

`sp_executesql` carries its own parameter list, declared inline as a literal string - `EXEC sp_executesql @sql, N'@Rate decimal(9,4)', @Rate = @callerVariable` - rather than through `sys.parameters` on a catalog-known procedure. This rule parses that literal parameter-definition string the same way SQL Server itself does, resolves each declared parameter's type, and compares it against the caller-side variable bound to it, exactly like the static EXEC call-graph argument-mismatch rule does for a real procedure's declared signature. When the caller's variable risks losing information on the way in - a DECIMAL variable with fewer fractional digits than the declared parameter expects, an INT passed where the declared parameter is a narrower type, a string variable shorter than the declared parameter's length - the value is silently narrowed during parameter marshalling, before the dynamic batch itself ever runs.

This is the same assignment-shaped conversion as the static call-graph rule, only the source of the target type differs: here it comes from the literal string `sp_executesql` itself parses at the call site, not from a procedure's catalog-declared signature. The check only fires when that parameter-definition string is itself a literal - if it's built from a variable or concatenation, the declared types aren't statically decidable and nothing is reported.

A literal default in the parameter-definition string - `N'@p varchar(3) = ''abcdef'''` - is narrowed the same way when the call omits the argument: the engine converts the default to the declared type without an error, so the parameter holds `abc`.

The same assignment happens in reverse for an OUTPUT parameter: at the end of the call, the dynamic batch's own final parameter value is implicitly converted to the caller-side variable's declared type and assigned back. A narrower caller-side variable loses information at that point exactly as it would on the way in.

## How can I fix it?

### A narrower declared parameter silently truncates a wider caller variable

**Noncompliant code example**

```sql
DECLARE @sql NVARCHAR(MAX) = N'UPDATE dbo.Products SET Sku = @SkuCode';
DECLARE @sku VARCHAR(20) = 'WIDGET-2024-CLEARANCE';
EXEC sp_executesql @sql, N'@SkuCode VARCHAR(10)', @SkuCode = @sku;
```

@sku is VARCHAR(20), but the parameter-definition string only declares @SkuCode as VARCHAR(10) - the value is silently truncated at parameter marshalling, before the dynamic batch's UPDATE ever runs, and the mismatch is invisible unless the caller's declaration and the parameter-definition string are compared side by side.

**Compliant solution**

```sql
DECLARE @sql NVARCHAR(MAX) = N'UPDATE dbo.Products SET Sku = @SkuCode';
DECLARE @sku VARCHAR(20) = 'WIDGET-2024-CLEARANCE';
EXEC sp_executesql @sql, N'@SkuCode VARCHAR(20)', @SkuCode = @sku;
```

The declared parameter's length now matches @sku exactly - the value crosses into the dynamic batch with no implicit truncation.

### An OUTPUT parameter's final value silently rounded on the way back

**Noncompliant code example**

```sql
DECLARE @sql NVARCHAR(MAX) = N'SET @Tax = 12.3456';
DECLARE @tax DECIMAL(4,1);
EXEC sp_executesql @sql, N'@Tax DECIMAL(10,4) OUTPUT', @Tax = @tax OUTPUT;
```

The dynamic batch computes a DECIMAL(10,4) result, but @tax can only hold one fractional digit - the value is silently rounded when SQL Server copies the OUTPUT parameter's final value back into @tax at the end of the call.

**Compliant solution**

```sql
DECLARE @sql NVARCHAR(MAX) = N'SET @Tax = 12.3456';
DECLARE @tax DECIMAL(10,4);
EXEC sp_executesql @sql, N'@Tax DECIMAL(10,4) OUTPUT', @Tax = @tax OUTPUT;
```

@tax now matches the declared OUTPUT parameter's type and scale exactly - the final value crosses back with no implicit narrowing conversion.

---

Generated by `silentscan rules-doc` from RuleCatalog/RuleDocs - do not hand-edit.
