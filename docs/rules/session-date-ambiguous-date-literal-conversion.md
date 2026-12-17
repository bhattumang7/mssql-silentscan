---
title: "Ambiguous Date Literal Conversion - SilentScan rules"
description: "A string literal that becomes a date or time value - by CAST, TRY_CAST or style-less CONVERT, by comparison with or assignment to a date/time column or variable, or as a procedure or date function argument - is one where both the day and month positions parse as valid month numbers (e.g. '03/04/2026', with or without a trailing time such as ' 10:00') - oracle-confirmed the identical literal resolves to a different real date depending purely on the session's own DATEFORMAT/LANGUAGE, with no SET DATEFORMAT statement required anywhere in the module for the risk to exist."
---

[SilentScan](../index.md) / [All rules](../rules.md) / [Conversions &amp; silent write loss](../rules.md#conversions)

# Ambiguous Date Literal Conversion

`silentscan/session-date/ambiguous-date-literal-conversion`

A medium-confidence or low-confidence finding of this same rule links here too - only the finding's certainty differs, not the underlying issue.

## Why is this an issue?

A string literal that becomes a date or time value - by CAST, TRY\_CAST or style-less CONVERT, by comparison with or assignment to a date/time column or variable, or as a procedure or date function argument - is one where both the day and month positions parse as valid month numbers (e.g. '03/04/2026', with or without a trailing time such as ' 10:00') - oracle-confirmed the identical literal resolves to a different real date depending purely on the session's own DATEFORMAT/LANGUAGE, with no SET DATEFORMAT statement required anywhere in the module for the risk to exist. The same ambiguity applies to a separated year-first literal (e.g. '2026-04-03') cast to DATETIME or SMALLDATETIME specifically - oracle-confirmed that shape is DATEFORMAT-dependent for those two legacy types alone, unlike DATE/DATETIME2/DATETIMEOFFSET, which always parse it as ISO year-month-day regardless of DATEFORMAT.

A `CAST` or a style-less `CONVERT` of a string literal to a date/time type is resolved using the session's own `DATEFORMAT`/default language at the moment the statement runs - for an AMBIGUOUS literal like `'03/04/2026'`, where the day and month positions could each plausibly be either number, that means the exact same literal, in the exact same module, resolves to a different real date depending purely on session state the module's own text never mentions.

No `CAST` is needed for this. The same parsing applies when the literal is compared with a date/time column or variable, assigned to one by `DECLARE`, `SET`, `INSERT` or `UPDATE`, passed to a date/time procedure parameter or to a date function, or given to `TRY_CAST`.

This is a broader risk than the sibling `SET DATEFORMAT`/`SET DATEFIRST` rules: those fire only when the module's own body contains an explicit `SET DATEFORMAT`. Oracle-confirmed directly that the ambiguity exists with no `SET DATEFORMAT` anywhere at all - with the session language left at `us_english`, `CAST('02/03/2024' AS date)` resolves to February 3; after only `SET LANGUAGE British` (still no `SET DATEFORMAT` statement anywhere), the identical literal resolves to March 2. A caller connecting with a different default language, or a later change to the connection's own settings, silently changes what this module's own literal means - with nothing in the module's own text to reveal the dependency.

A `CONVERT` call that supplies an explicit style code (for example, style 103 for `dd/mm/yyyy`) is unaffected: the style code fixes the interpretation regardless of session state, so it is not flagged.

A separated year-first literal like `'2026-04-03'` looks like ISO format but is not always safe: oracle-confirmed it is still `DATEFORMAT`-dependent when cast to `DATETIME` or `SMALLDATETIME` specifically, silently swapping month and day under `SET DATEFORMAT dmy`. `DATE`, `DATETIME2`, and `DATETIMEOFFSET` always parse this exact same literal as year-month-day regardless of `DATEFORMAT`, so it is only flagged for the two legacy types.

## How can I fix it?

Use an unambiguous ISO date literal format (YYYYMMDD) instead of a slash/dot/dash- separated literal whose day and month positions could each be either number - ISO format parses identically regardless of the session's DATEFORMAT or default language.

### An ambiguous literal cast to date with no SET DATEFORMAT anywhere

**Noncompliant code example**

```sql
CREATE PROCEDURE dbo.GetEventsOnDate AS
BEGIN
    SELECT EventId FROM dbo.Events WHERE EventDate = CAST('02/03/2024' AS date);
END;
```

With the caller's session language at us\_english this resolves to February 3, 2024; with British instead, the identical literal resolves to March 2, 2024 - a silent, caller-dependent correctness bug with no SET DATEFORMAT statement anywhere in this procedure to reveal the dependency.

**Compliant solution**

```sql
CREATE PROCEDURE dbo.GetEventsOnDate AS
BEGIN
    SELECT EventId FROM dbo.Events WHERE EventDate = CAST('20240203' AS date);
END;
```

The ISO YYYYMMDD literal parses to February 3, 2024 regardless of the caller's session DATEFORMAT or default language - no ambiguity, nothing to depend on.

---

Generated by `silentscan rules-doc` from RuleCatalog/RuleDocs - do not hand-edit.
