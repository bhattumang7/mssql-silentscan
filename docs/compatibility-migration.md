---
title: "Compatibility level migration"
description: "How SQL Server's database compatibility level and cardinality estimator choice change results, plans and estimates, and what that means when an application moves from an old level or the legacy estimator to the latest one."
---

[SilentScan](index.md) · [Rules](rules.md) · [GitHub](https://github.com/bhattumang7/mssql-silentscan)

<a id="main"></a>

Technical reference · SQL Server compatibility level and cardinality estimator

# Moving up a compatibility level: what actually changes

How the database compatibility level and the cardinality-estimator choice change query results, plan shapes and row estimates in SQL Server, level by level from 100 to 170, and what that means for an application that still runs on an old level or on the legacy estimator.

## Contents

1. [Reading this page](#reading)
2. [How the engine decides](#mechanism)
   1. [Three kinds of level reader](#readers)
   2. [Optimizer level and the statement hint](#optimizer-level)
   3. [The hotfix switch](#hotfix)
   4. [Language and conversion level](#language-level)
   5. [Which cardinality estimator runs](#estimator-choice)
   6. [Plan guides, Query Store hints, QUERYTRACEON](#hint-sources)
   7. [Summary matrix](#matrix)
3. [100 → 110](#l110)
4. [110 → 120](#l120)
5. [120 → 130](#l130)
   1. [Conversion semantics: silent result changes](#l130-results)
   2. [Persisted values and DBCC](#l130-persisted)
   3. [Seeks through conversions](#l130-seek)
   4. [Plan shape and performance](#l130-plan)
6. [130 → 140](#l140)
7. [140 → 150](#l150)
8. [150 → 160](#l160)
9. [160 → 170](#l170)
10. [Legacy versus new estimator](#estimator)
    1. [Fixed guesses](#ce-guesses)
    2. [Combining predicates and IN lists](#ce-combine)
    3. [Fixed row sources](#ce-sources)
    4. [Joins](#ce-joins)
    5. [What model versions change](#ce-versions)
    6. [What is decidable](#ce-decidable)
11. [Changes that add or remove an error](#errors)
12. [Migration strategy](#strategy)

<a id="reading"></a>

## Reading this page

Every behaviour below is described as the engine applies it: what triggers it in T-SQL, what changes, what switches it back or forward, whether a static scan of code plus schema can tell that it applies, and what to change in the application. The levels are the database compatibility levels SQL Server accepts: 100, 110, 120, 130, 140, 150, 160 and 170. A change listed under a level applies at that level and every later one.

- \[Result\]silently different value or row set
- \[Data loss\]precision, scale or value dropped
- \[Plan\]plan shape, parallelism, per-row work
- \[Estimate\]row estimate only
- \[Error\]an error appears or disappears

"Static" in each entry answers one question: could a tool decide, from the T-SQL text and the database catalog alone, that this behaviour applies to a given statement? Many estimate and plan differences depend on statistics and data distribution; they are listed because they explain why a plan changes after a move, but they cannot be predicted per statement.

<a id="mechanism"></a>

## How the engine decides

<a id="readers"></a>

### Three kinds of level reader

There is no single "compatibility level" inside the engine. Each decision reads one of three derived values, and the three respond differently to hints and switches. Getting this wrong is the most common reason a migration plan does not behave as expected: a statement hint that pins the optimizer to an old level does nothing for conversion results, and the hotfix switch that unlocks newer optimizer behaviour does not unlock everything that changed at a level.

| Reader | Value it uses | Statement level hint | Hotfix switch | Examples |
| --- | --- | --- | --- | --- |
| **Gated optimizer decisions** | Optimizer level | Honoured | Lifts every gate at once | Most estimator refinements, exploration rules, costing changes, window-function variable pushdown (160), OR index-union limit (160), spatial SRID filter (140), trie estimates (170) |
| **Direct optimizer comparisons** | Optimizer level | Honoured | Not lifted | Parallel `INSERT ... SELECT` (130), batch-mode sort and window aggregates (130), foreign-key check plan (130), narrow DML plans with a nonclustered columnstore (140), batch mode on rowstore (150), row-mode memory grant feedback (150), `SESSION_CONTEXT` parallelism (150), PSP (160), optional parameter optimization (170), star-join rules under join hints (170) |
| **Pre-optimizer decisions** | Optimizer level, with the statement hint read directly | Honoured, even when the hint feature is switched off | Not lifted | Scalar UDF inlining (150), table-variable deferred compilation (150) |
| **Language and conversion** | Language level | Ignored | Ignored | Every conversion and built-in change at 130, date-to-string language at 120, SOUNDEX, SUBSTRING and xml behaviour at 110 |

<a id="optimizer-level"></a>

### Optimizer level and the statement hint

The optimizer level is fixed once per statement compilation.

```
base = level recorded for the executing module, if any
       else the current database's compatibility level
       (internal statistics queries run at the latest level, 170)

h = first QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_n in the statement's hint set
if h is present
   and the level-hint feature is on            -- off only with global trace flag 11041
   and (h <> 170 or level 170 is available on this build):
    optimizerLevel = h
else:
    optimizerLevel = base
```

- Only `n` = 100, 110, 120, 130, 140, 150, 160 and 170 are honoured. There is no hint for 80, 90 or 125.
- Two different `QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_n` hints in one statement are a compile error.
- The 170 hint is ignored silently (no error) on a build where level 170 is not available, and the same availability switch decides whether `ALTER DATABASE ... SET COMPATIBILITY_LEVEL = 170` is accepted. It is on by default in SQL Server 2025: on an unmodified SQL Server 2025 instance the system databases and new databases are at level 170, `ALTER DATABASE ... SET COMPATIBILITY_LEVEL = 170` is accepted, and `USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_170')` is accepted; a hint with a level that does not exist (165) is error 10715, a second different level hint is error 4136, and a level other than 100 to 170 in `ALTER DATABASE` is error 15048. New databases inherit their compatibility level from `model`, so `ALTER DATABASE model SET COMPATIBILITY_LEVEL = 160` changes the default for newly created databases (observed: `CREATE DATABASE` then creates the database at 160 while `master` remains at 170). The 170 availability switch itself has no trace flag, `sp_configure` option or database scoped configuration to disable it on a boxed instance.
- Trace flag 11041 is read only as a global flag. It switches the whole level-hint feature off for the gated and direct optimizer readers, but the two pre-optimizer readers (scalar UDF inlining and table-variable deferred compilation) still read the raw hint, and they do so without the 170 availability check.
- The hint never reaches the language level. A `QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_120` hint on a database at 130 keeps the 130 conversion results.

<a id="hotfix"></a>

### The hotfix switch

One per-statement bit, set when any of these is true. It is a plain OR; there is no precedence between the sources.

```
hotfix = USE HINT('ENABLE_QUERY_OPTIMIZER_HOTFIXES') in the statement
      or trace flag 4199 is on globally
      or trace flag 4199 is on for the session (DBCC TRACEON or OPTION (QUERYTRACEON 4199))
      or database scoped configuration QUERY_OPTIMIZER_HOTFIXES = ON
         (the FOR SECONDARY value when running on a readable secondary)
```

The bit lifts every gated optimizer decision of every level at once: with it, a database at 100 gets the 130, 140, 150, 160 and 170 gated behaviour. It cannot be used to switch a gate back off: at or above the gate's level the gate is always on, and only a lower level hint turns it off. The bit never changes the optimizer level itself, never changes which estimator runs, never changes the estimator model version, and never lifts a direct comparison or a language-level decision.

```
gatedChange(N)  = optimizerLevel >= N  or hotfix
directChange(N) = optimizerLevel >= N
languageChange(N) = languageLevel >= N
```

<a id="language-level"></a>

### Language and conversion level

Built-in functions, conversions, comparisons between date and time types and a few binder decisions read the language level:

```
languageLevel = level recorded for the executing module when it was compiled, if any
                else the current database's compatibility level
-- never the QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_n hint, never the hotfix switch

correctedConversions =                      -- the level 130 conversion semantics
       the code runs in a natively compiled module      -- at any level
    or languageLevel >= 130
    or (running inside DBCC CHECKDB / CHECKTABLE / CHECKCONSTRAINTS or a ledger check
        and trace flag 139 is on globally)
```

The corrected-conversion switch decides every result change listed under [level 130](#l130-results). The trace flag 139 escape is not available to user queries; it exists so that consistency checks can evaluate persisted expressions with the 130 rules while the database is still below 130 (see [Persisted values and DBCC](#l130-persisted)). Trace flag 139 is read only as a global flag.

Computed columns, CHECK constraints, filtered-index predicates and indexed-view expressions get no special level. They are evaluated with the level in force when the row is written.

<a id="estimator-choice"></a>

### Which cardinality estimator runs

There are two estimators: the legacy one and the new one (introduced at 120). The new one also reports a model version that follows the optimizer level. The choice is made per statement, first match wins:

```
newByLevel = optimizerLevel >= 120

if USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION'):
    estimator = legacy                          -- beats everything, including trace flag 2312
elif USE HINT('FORCE_DEFAULT_CARDINALITY_ESTIMATION'):
    estimator = newByLevel ? new : legacy       -- ignores the DSC, 9481 and 2312; a no-op below 120
elif (LEGACY_CARDINALITY_ESTIMATION = ON or trace flag 9481) and trace flag 2312:
    -- both ignored; a message says so and the extended event
    -- query_optimizer_force_both_cardinality_estimation_behaviors fires
    estimator = newByLevel ? new : legacy
elif trace flag 2312:
    estimator = new                             -- the only way to the new estimator below 120
elif trace flag 9481 or LEGACY_CARDINALITY_ESTIMATION = ON:
    estimator = legacy
else:
    estimator = newByLevel ? new : legacy
```

- `LEGACY_CARDINALITY_ESTIMATION` is read from the current database; on a readable secondary the `FOR SECONDARY` value is used.
- Trace flags 9481 and 2312 are honoured globally, per session and through `QUERYTRACEON`.
- The optimizer level used here is the one after the statement hint, so `QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_110` on a database at 160 also selects the legacy estimator, unless trace flag 2312 is on.
- Trace flag 4199 and the hotfix switch take no part in the choice.
- `FORCE_LEGACY_CARDINALITY_ESTIMATION` cannot be combined with `ASSUME_JOIN_PREDICATE_DEPENDS_ON_FILTERS`, `ASSUME_PARTIAL_CORRELATION_FOR_FILTER_ESTIMATES` or `ASSUME_CORRELATED_DISTINCT_VALUES` (compile error).

| Optimizer level | Estimator by default | Showplan `CardinalityEstimationModelVersion` |
| --- | --- | --- |
| below 120, or legacy chosen at any level | legacy | 70 (legacy) |
| 120 (or below 120 with trace flag 2312) | new | 120 |
| 130 | new | 130 |
| 140 | new | 140 |
| 150 | new | 150 |
| 160 | new | 160 |
| 170 | new | 170 |

The model version itself changes very little (see [What model versions change](#ce-versions)). The large estimate differences are between legacy and new, and the per-level refinements run through the gated optimizer decisions, so they follow the hotfix switch and apply in both estimators wherever the code is shared.

<a id="hint-sources"></a>

### Plan guides, Query Store hints and QUERYTRACEON

- **Plan guides replace, they do not merge.** When a plan guide matches, its `OPTION` text becomes the statement's complete hint set; hints written in the statement are discarded.
- **Query Store hints replace both.** A Query Store hint set is applied after any plan guide and replaces whatever hint set the statement had, including a plan guide's. In-text hints do not win on a conflict and are not merged.
- Because the level hint and the hotfix hint are read from the final hint set, a level hint coming from a plan guide or Query Store acts exactly like one written inline, and a plan guide or Query Store hint can also remove an inline level hint by replacing the set.
- Query Store hints cannot carry `USE PLAN`, table hints, `DISABLE_TSQL_SCALAR_UDF_INLINING`, `DISABLE_DEFERRED_COMPILATION_TV`, `FORCE_DEFERRED_COMPILATION_TV`, `IGNORE_IDENTITY_INSERT_CHECK`, `ASSUME_CORRELATED_DISTINCT_VALUES` and a few other hints. Scalar UDF inlining and table-variable deferred compilation are therefore controllable only in the statement text or with database scoped configurations.
- **QUERYTRACEON** in statement text needs sysadmin membership. Without it the statement fails to compile with error 2571 (no permission to run DBCC TRACEON). No other permission (ALTER TRACE, CONTROL SERVER, db\_owner) is accepted. A plan guide is checked when it is created, so a plan guide can apply `QUERYTRACEON` for any later caller.
- A `QUERYTRACEON` flag is set as a session trace flag for the duration of that statement's compilation and then restored. There is no allow-list: any flag number below 17700 is accepted by the parser, and any below 17699 is set. Flags that the engine reads only as global flags (for example 139 and 11041) are not affected by `QUERYTRACEON`.
- Some hint and trace-flag pairs are compile errors in the same statement, for example `FORCE_LEGACY_CARDINALITY_ESTIMATION` with `QUERYTRACEON 2312` (and with the estimator-model flags 2363, 9471 to 9480, 9482 to 9484, 9486 to 9491 and 10074), `FORCE_DEFAULT_CARDINALITY_ESTIMATION` with 9481, `ASSUME_FULL_INDEPENDENCE_FOR_FILTER_ESTIMATES` with 9471, `ASSUME_MIN_SELECTIVITY_FOR_FILTER_ESTIMATES` with 9472, the batch-mode hints with 9453.
- `OPTION (QUERYTRACEON 11034)` is accepted but has no effect on table-variable deferred compilation. At level 130, a table variable holding 5,000 rows read with `WHERE i > 0` is estimated at 1 row both without the option and with it. The same statement is estimated at 1,500 rows (30 percent of 5,000) under `USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_150')` and under the session-level `DBCC TRACEON (11034)`. The flag has to be on before the statement is compiled; the option is applied too late for this decision.
- `QUERYTRACEON` inside a Query Store hint is applied to the plan: a hint `OPTION (QUERYTRACEON 9481)` set with `sys.sp_query_store_set_hints` changes the plan to `CardinalityEstimationModelVersion="70"` and the plan shows `QueryStoreStatementHintText`. A caller who is not sysadmin (here a `db_owner` user) can store such a hint, but when that caller's execution has to compile the statement, the compile fails with error 2571 (`User '...' does not have permission to run DBCC TRACEON.`). A non-sysadmin caller that runs the statement while a plan compiled by a sysadmin caller is in the plan cache gets that plan and no error, so the failure depends on who compiles first. A `USE HINT` hint in a Query Store hint has no such restriction. A `QUERYTRACEON` option in the statement text of a non-sysadmin session fails with error 2571 at compile time for any flag (4199, 9481, 11034 tried).

Static consequence: plan guides and Query Store hints are not visible in the code. Any conclusion drawn from hints in the statement text holds only if no plan guide or Query Store hint replaces them.

<a id="matrix"></a>

### Summary matrix

| Setting | Optimizer gates | Direct optimizer comparisons | UDF inlining, TV deferred compilation | Estimator choice | Conversion results |
| --- | --- | --- | --- | --- | --- |
| Database level | yes | yes | yes | yes (below 120 legacy) | yes |
| `QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_n` | yes | yes | yes | yes | no |
| Hotfix (4199, DSC, hint) | yes, all levels at once | no | no | no | no |
| `LEGACY_CARDINALITY_ESTIMATION`, 9481 | no | no | no | yes | no |
| `FORCE_LEGACY` / `FORCE_DEFAULT_CARDINALITY_ESTIMATION` | no | no | no | yes | no |
| Trace flag 2312 | no | no | no | yes (new even below 120) | no |
| Natively compiled module | - | - | - | - | yes (always 130 semantics) |

<a id="l110"></a>

## 100 → 110

All changes at 110 are language-level changes: the statement hint and the hotfix switch do not affect them. They matter only for databases still at 100.

<a id="soundex"></a>

#### SOUNDEX uses a different algorithm \[Result\]

**Trigger:** `SOUNDEX(x)`, anywhere, including persisted computed columns and indexed views.

**Change:** Both algorithms keep the first letter (uppercased) and map the remaining letters to digit codes (B F P V = 1; C G J K Q S X Z = 2; D T = 3; L = 4; M N = 5; R = 6; vowels, H, W, Y = 0). A non-letter stops the scan. The output is the first letter plus three digits.

- **Below 110**: a following letter with the same code as the first letter is emitted; a code-0 letter (vowel, H, W or Y) separates equal codes, so a code repeated across H or W is emitted twice.
- **110 and later**: a following letter with the same code as the first letter is skipped; an uppercase `H` or `W` does not separate equal codes (the code is emitted once), while lowercase `h` and `w` separate them like vowels, because only the first letter is case-converted.

Observed values at level 100 and at level 110:

| Expression | 100 | 110 |
| --- | --- | --- |
| `SOUNDEX('Pfister')`, `SOUNDEX('PFISTER')` | `P123` | `P236` |
| `SOUNDEX('Pfizer')` | `P126` | `P260` |
| `SOUNDEX('ASHCRAFT')`, `SOUNDEX('AsHcraft')`, `SOUNDEX('ASHcraft')` | `A226` | `A261` |
| `SOUNDEX('Ashcraft')`, `SOUNDEX('ashcraft')`, `SOUNDEX('AshCraft')` (lowercase `h`) | `A226` | `A226` |
| `SOUNDEX('ASWC')` / `SOUNDEX('Aswc')` | `A220` / `A220` | `A200` / `A220` |
| `SOUNDEX('BsHs')` / `SOUNDEX('Bshs')` | `B220` / `B220` | `B200` / `B220` |
| `SOUNDEX('Tymczak')`, `SOUNDEX('Robert')`, `SOUNDEX('Honeyman')` | `T522`, `R163`, `H555` | same |

Level 120 gives the same values as 110. The case of the letters decides the 110 result: an uppercase `H` or `W` between two letters with the same code lets the code be emitted once, a lowercase `h` or `w` separates them, so the mixed-case name `Ashcraft` does not change between 100 and 110 while `ASHCRAFT` does.

**Persisted:** When `ALTER DATABASE ... SET COMPATIBILITY_LEVEL` crosses 110 in either direction, persisted computed columns and indexed views that use `SOUNDEX` are un-persisted (the same happens for computed columns over these geography methods: `Parse`, `GeomFromGML`, the `ST...FromText` and `ST...FromWKB` constructors, `STUnion`, `STIntersection`, `STDifference`, `STSymDifference`, `STBuffer`, `BufferWithTolerance`, `Reduce`). `sys.dm_db_objects_disabled_on_compatibility_level_change` lists them.

**Static:** Yes for the presence of `SOUNDEX` and the level; the value change depends on the argument (literals can be evaluated).

**Do this:** Recompute any stored SOUNDEX codes after the move; codes stored by the application in ordinary columns are not recomputed by the engine and will no longer match newly computed ones.

<a id="dbcs-substring"></a>

#### SUBSTRING past the end of a double-byte varchar returns NULL \[Result\]

**Trigger:** `SUBSTRING(col, start, len)` on `varchar` or `varchar(max)` whose collation uses a double-byte code page (932, 936, 949, 950: Japanese, Chinese, Korean collations), where `start` lands beyond the last character but within the byte length.

**Change:** Below 110 the result is `NULL`; at 110 and later it is the empty string. The NULL propagates through concatenation and makes predicates unknown. Single-byte code pages and `nvarchar` are unaffected.

**Static:** Partial: collation code page and level are catalog facts; whether a start position runs past the end is data.

**Do this:** Make the intended outcome explicit: `ISNULL(SUBSTRING(...), '')` when an empty string is wanted, or a length check when the code relied on the NULL.

<a id="xml-exist"></a>

#### `xml.exist() = 0` on a nullable xml column includes NULL rows \[Result\]

**Trigger:** `xmlcol.exist('...')` compared with the constant 0 or 1 using `=` or `<>`, on a nullable xml column.

**Change:** The comparison is rewritten to EXISTS or NOT EXISTS with a NULL check. The positive forms (`= 1`, `<> 0`) always add `AND xmlcol IS NOT NULL`. The negative forms (`= 0`, `<> 1`) add `AND xmlcol IS NOT NULL` at 110 and later (NULL rows excluded) but `OR xmlcol IS NULL` below 110 (NULL rows included). Comparisons with other constants or with NULL are level independent. Observed on a table with rows `<a/>`, `<b/>` and NULL (ids 1, 2, 3) and the path `/a`:

| Predicate | 100 | 110 and 120 |
| --- | --- | --- |
| `x.exist('/a') = 0` | ids 2, 3 | id 2 |
| `x.exist('/a') <> 1` | ids 2, 3 | id 2 |
| `NOT x.exist('/a') = 1` | ids 2, 3 | id 2 |
| `x.exist('/a') = 1`, `x.exist('/a') <> 0` | id 1 | id 1 |

Running `xml.exist` in a predicate needs `SET QUOTED_IDENTIFIER ON`; without it the statement fails with error 1934.

**Static:** Yes: predicate shape, column nullability and level.

**Do this:** Write the NULL handling explicitly: `(x.exist('/a') = 0 OR x IS NULL)` if NULL rows are wanted.

<a id="openxml-decimal"></a>

#### OPENXML column of an alias type on decimal loses its scale \[Data loss\]

**Trigger:** `OPENXML ... WITH (col MyDecimalAlias)` where the column type is a user-defined alias type whose base type is `decimal`. A column declared directly as `decimal(p,s)` is unaffected.

**Change:** Below 110 the column is rebuilt as `numeric(18,0)`: the fraction is dropped and precision is capped at 18. At 110 and later the alias type's own precision and scale are used.

**Static:** Yes: the WITH clause, the alias type's base type and the level.

**Do this:** Declare the base type explicitly in the WITH clause.

<a id="bin2-note"></a>

#### No level effect on BIN2, \_SC or UTF-8 string functions

LEN, SUBSTRING, LEFT, RIGHT, CHARINDEX, LTRIM, RTRIM, TRIM, TRANSLATE, REVERSE and STUFF contain a 110 switch for a trailing-sensitive binary collation flag, but no collation name produces that flag. In practice the level does not change these functions for any collation: `_SC` collations get supplementary-character-aware behaviour at every level, and `BIN2`, `_UTF8` and every other suffix behave the same at every level.

<a id="sign-note"></a>

#### No level effect on `SIGN` of `decimal(38,38)`

The result type of `SIGN` on `decimal(38,38)` is `decimal(38,37)` at every level from 100 to 170 (observed through `sql_variant_property` and `sys.dm_exec_describe_first_result_set`): `SIGN(0.5)` is `1.0000000000000000000000000000000000000`, `SIGN(-0.25)` is `-1.0000000000000000000000000000000000000` and `SIGN(0)` is `0.0000000000000000000000000000000000000`. Other types keep their own type (`decimal(10,2)` gives `decimal(10,2)`, `decimal(38,0)` gives `decimal(38,0)`, `money` gives `money`, `float` gives `float`).

<a id="rowcount-top"></a>

#### DML always gets a ROWCOUNT Top below 110 \[Plan\]

Below 110 every INSERT, UPDATE, DELETE and MERGE plan gets the operator that enforces `SET ROWCOUNT`, even when ROWCOUNT is 0. From 110 the operator is added only when ROWCOUNT is actually set. The cost is negligible; listed for completeness.

<a id="spatial-scheme"></a>

#### Default tessellation scheme of a new spatial index \[Plan\]

`CREATE SPATIAL INDEX` without a `USING` clause gets the legacy `GEOMETRY_GRID` / `GEOGRAPHY_GRID` scheme below 110 and the automatic grid scheme from 110. Visible in `sys.spatial_indexes.tessellation_scheme`. Existing indexes keep their scheme. Static: yes, from the DDL. Fix: name the scheme explicitly.

<a id="l120"></a>

## 110 → 120

The new cardinality estimator becomes the default at optimizer level 120 (see [Legacy versus new estimator](#estimator)). The rest of this section is language-level behaviour.

<a id="date-language"></a>

#### Converting a `date` to text starts to follow the session language \[Result\]

**Trigger:** `CAST` or `CONVERT` of a value of type `date` (only `date`, not `datetime`, `smalldatetime`, `datetime2`, `datetimeoffset` or `time`, which use the session language at every level) to `varchar`/`nvarchar`, with a style that prints a month name: 0 (the default), 6, 7, 9, 13, 100, 106, 107, 109, 113. Styles 130 and 131 print Hijri names regardless of language; all other styles print digits only.

**Change:** Below 120 the month name is always the English abbreviation (`Jan Feb Mar ...`). From 120 it comes from the session language. Unaffected languages: us\_english, British, Arabic. Examples of the month tokens used from 120: German `Jan Feb Mär Apr Mai Jun Jul Aug Sep Okt Nov Dez`, French `janv févr mars avr mai juin juil août sept oct nov déc`, Spanish `Ene Feb Mar Abr May Jun Jul Ago Sep Oct Nov Dic`, Italian `gen feb mar apr mag giu lug ago set ott nov dic`, Japanese, Korean and Chinese print `01`..`12`, Czech, Polish and Slovak print Roman numerals `I`..`XII`.

```
SET LANGUAGE German;
SELECT CONVERT(varchar(30), CAST('2024-03-05' AS date), 106);
-- below 120: 05 Mar 2024
-- 120+     : 05 Mär 2024
```

Observed month tokens at level 120 for style 106 on a `date` (the same tokens appear in every style that prints a month name):

| Language | January to December |
| --- | --- |
| German | `Jan Feb Mär Apr Mai Jun Jul Aug Sep Okt Nov Dez` |
| French | `janv févr mars avr mai juin juil août sept oct nov déc` |
| Spanish | `Ene Feb Mar Abr May Jun Jul Ago Sep Oct Nov Dic` |
| Italian | `gen feb mar apr mag giu lug ago set ott nov dic` |
| Japanese, Korean, Simplified Chinese | `01 02 03 04 05 06 07 08 09 10 11 12` |
| Czech, Polish, Slovak | `I II III IV V VI VII VIII IX X XI XII` |
| us\_english, British, Arabic | `Jan Feb Mar Apr May Jun Jul Aug Sep Oct Nov Dec` (same at every level) |

For `CAST('2024-03-05' AS date)` in German at level 120: style 106 gives `05 Mär 2024`, 107 `Mär 05, 2024`, 6 `05 Mär 24`, 7 `Mär 05, 24`, 0, 100, 9 and 109 `Mär 5 2024`, 13 and 113 `05 Mär 2024`. At level 110 every one of these prints the English token in every language (for example `05 Mar 2024`). A `datetime` value converted with style 106 already prints `05 Mär 2024` in German at level 110.

**Static:** Partial: the operand type, style and level are static; the session language is a run-time property.

**Do this:** Use a digits-only style (for example 23 or 112) for anything machine-read, or `FORMAT` with an explicit culture.

<a id="merge-action"></a>

#### `MERGE ... OUTPUT $action` changes collation \[Result\]

**Trigger:** Comparing or grouping `$action` in a database whose `CATALOG_COLLATION` differs from the database collation.

**Change:** `$action` is an `nvarchar(10)` value `'INSERT'`, `'UPDATE'` or `'DELETE'`. Below 120 it carries the catalog collation; from 120 the database (data) collation. Where the two are equal nothing changes. Observed in a database with data collation `Latin1_General_100_CS_AS` and catalog collation `SQL_Latin1_General_CP1_CI_AS`: from 120, `$action = 'insert'` matches no row and `$action = 'INSERT'` matches (the data collation is case-sensitive; a variable or an `IN` list behaves the same). At 110 and 100 the same comparison with a string constant or variable fails to compile with error 468 (`Cannot resolve the collation conflict between "Latin1_General_100_CS_AS" and "SQL_Latin1_General_CP1_CI_AS" in the equal to operation.`), so the level-dependent outcome in such a database is an error below 120 and a case-sensitive comparison from 120, not a silent change of matches. An explicit `COLLATE` on `$action` works at every level.

**Static:** Yes when both collations are read from the catalog.

**Do this:** Compare `$action` with uppercase literals, or add an explicit `COLLATE`.

<a id="alter-trigger"></a>

#### `ALTER TRIGGER` re-enables a disabled trigger below 120 \[Result\]

Below 120, `CREATE` and `ALTER TRIGGER` clear the disabled flag, so altering a disabled trigger makes it fire again. From 120 the disabled state is preserved. A deployment script that alters triggers on a database below 120 silently turns disabled triggers back on. Static: it is DDL-time behaviour, visible from deployment scripts, not from a scan of existing objects. Observed in `sys.triggers.is_disabled` after `DISABLE TRIGGER` (value 1): `ALTER TRIGGER` and `CREATE OR ALTER TRIGGER` leave it 0 at levels 100 and 110 and keep it 1 at levels 120 and 130.

<a id="mpdiv"></a>

#### Decimal division: quotient-digit correction \[Result\]

Below 120 (outside natively compiled modules) the long division used for `decimal`/`numeric` and `money` division and modulo uses an older quotient-digit correction that can leave a quotient digit one too small for particular operand bit patterns. It is reached only when the divisor is wider than 32 bits and the dividend wider than 64 bits (roughly precision above 19 digits). The defect depends on the values, so it is not statically decidable and no rule is possible; the reading of the old loop is inferred.

<a id="l130"></a>

## 120 → 130

Level 130 carries the largest set of silent result changes. They all come from one language-level switch, the corrected conversion semantics described in [Language and conversion level](#language-level). None of them is affected by the statement level hint or the hotfix switch; all of them apply in natively compiled modules at every level.

<a id="l130-results"></a>

### Conversion semantics: silent result changes

datetime stores the time of day as ticks of 1/300 second: `t` in 0 .. 25,919,999. A datetime displayed as `.003` is tick 1, exactly 3.333... ms; `.007` is tick 2, exactly 6.666... ms. Below 130 the engine first rounds ticks to whole milliseconds, `ms = floor((10t + 1) / 3)`; at 130 it works with the exact value `t / 300` s.

<a id="dt-compare"></a>

#### datetime compared with datetime2 or datetimeoffset \[Result\]

**Trigger:** Any comparison where one operand is `datetime` and the other `datetime2(s)` or `datetimeoffset(s)` with `s` ≥ 3: column against column, column against variable or parameter (the declared type decides), typed literals (`CAST('...' AS datetime2(7))`, ODBC escapes), every operator `= <> < <= > >=`, `BETWEEN` (each bound separately), `IN` (each element separately), join predicates.

**Change:** **Below 130** the datetime operand gets `CONVERT_IMPLICIT` to the other type at scale `max(3, s)`, through milliseconds. **At 130** no conversion is inserted; the two values are compared exactly on a common denominator:

```
datetime value  A = (days * 25,920,000 + t) * 100,000          -- units of 1/(3 * 10^7) s
datetime2(s)    B = (days2 * 86,400 * 10^s + t2) * 3 * 10^(7-s)
result          = A < B ? less : A = B ? equal : greater
```

- Ticks divisible by 3 (times ending `.000`, `.010`, `.020` ... `.990`) compare the same at both levels.
- Other ticks (`.003`, `.007`, `.013`, `.017` ...): below 130 `datetime '10:00:00.003' = datetime2(3) '10:00:00.003'` is true and so is the comparison with `datetime2(7) '10:00:00.0030000'`; at 130 both are false. Orderings flip inside the 0.33 ms window: below 130 the `.003` datetime compares as `.0030000`, at 130 as `.00333...`, so `datetime2(7) '.0033333'` is greater than it below 130 and smaller at 130.
- With `datetime2(0..2)` or `datetimeoffset(0..2)` nothing changes: such values are always whole multiples of 3 ticks.
- For `datetimeoffset` the datetime is taken at offset +00:00 on both sides. Observed at 120 and 130: `CAST('2020-01-01T10:00:00.010' AS datetime) = CAST('2020-01-01 15:30:00.010 +05:30' AS datetimeoffset(3))` is true (the same instant in UTC) and the same value against `10:00:00.010 +05:30` is false. For `.003` against `15:30:00.003 +05:30` the values are equal at 120 and the datetime is the greater one at 130.

Not affected: a string literal compared with a datetime column (the literal is converted to datetime, rounded to the nearest tick, at both levels); `smalldatetime` against `datetime` (exact either way; only the plan changes, the cast disappears at 130); `time` against any other date or time type (a compile error at every level: the types are incompatible in the operator).

`date` against `datetime`: below 130 the date is cast to datetime, and a date before 1753-01-01 raises the out-of-range conversion error; at 130 such a date simply compares as smaller, so the statement returns rows instead of failing.

Joins behave like the scalar comparison with every physical join. Observed with four datetime rows (`.003`, `.007`, `.010`, `.013`) joined on equality to the same four values stored as `datetime2(3)`, `datetime2(7)` and `datetimeoffset(3)`: at 120 each join returns 4 rows, and the `datetime2(3)` join returns 4 rows with `HASH`, `MERGE` and `LOOP` join hints; at 130 each join returns 1 row (the `.010` pair, whose tick is a multiple of 3), the `datetime2(3)` join also with all three join hints (`HASH` and `MERGE` on the `datetime2(7)` join too), and also under a `QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_120` hint on the 130 database. The rows that stop matching are exactly the ones with a tick that is not a multiple of 3, not all of them.

**Exits:** None except staying below 130. The level hint does not pin it.

**Static:** Yes: operand types from the catalog and declarations, scale, level. The rows affected are those with `t mod 3 ≠ 0`, about two thirds of all non-round values.

**Do this:** Compare like with like. Either migrate the datetime column to `datetime2(3)` (and its parameters with it), or declare the parameter or variable as `datetime` so no mixed comparison exists. An explicit `CAST(dtcol AS datetime2(3))` gives the same value at every level (see the next entry), at the cost of sargability on that column.

<a id="dt-convert"></a>

#### datetime converted to datetime2, time or datetimeoffset with scale 4..7 \[Data loss\]

**Trigger:** `CAST`, `CONVERT`, implicit conversion on `INSERT`, `UPDATE`, variable assignment or parameter passing from `datetime` to `datetime2(s)`, `time(s)` or `datetimeoffset(s)`.

**Change:**

```
below 130:  u = floor((t * 10 + 1) / 3)          -- milliseconds, nearest
            value at scale s >= 3 = u padded with zeros
130+:       u = floor((t * 100,000 + 1) / 3)     -- 100 ns units, nearest
            rounded half up to s digits
```

| datetime ends in | tick | scale 3 (both) | scale 4 below / 130 | scale 7 below | scale 7 at 130 |
| --- | --- | --- | --- | --- | --- |
| `.003` | 1 | `.003` | `.0030` / `.0033` | `.0030000` | `.0033333` |
| `.007` | 2 | `.007` | `.0070` / `.0067` | `.0070000` | `.0066667` |
| `.010` | 3 | `.010` | `.0100` / `.0100` | `.0100000` | `.0100000` |
| `23:59:59.997` | 25,919,999 | `.997` | `.9970` / `.9967` | `.9970000` | `.9966667` |

Target scale 0, 1, 2 or 3 gives the identical value at both levels for all 25,920,000 tick values, including the day carry: `23:59:59.997` becomes the next day's `00:00:00` at scales 0, 1 and 2 on both levels (scale 0 carries from `23:59:59.5`, scale 1 from `.95`, scale 2 only for `.997`). On `9999-12-31` the time is clamped instead (an error with trace flag 138, at every level). Scale 4..7 differs for every tick with `t mod 3 ≠ 0`: 17,280,000 of the 25,920,000 values.

**Static:** Yes: source type, target type and scale, level.

**Do this:** If the stored datetime2 values must keep matching values written before the move, convert through `datetime2(3)` explicitly, which is level independent. Long term, store `datetime2` at the source.

<a id="time-carry"></a>

#### time converted to a type with a date: carry at midnight \[Result\]

**Trigger:** `time(s)` converted to `datetime`, `smalldatetime`, `datetime2(d)` or `datetimeoffset(d)` where rounding to the target precision reaches 24:00.

**Change:** Below 130 the time is clamped to the last representable instant of 1900-01-01 (`23:59:59.997` for datetime, `23:59` for smalldatetime, `23:59:59.9...` for datetime2). At 130 it carries: the result is `1900-01-02 00:00`.

To datetime the rounding also changes: below 130 the time is first rounded half up to milliseconds and then to ticks with `ticks = floor((3 * ms + 5) / 10)` (two roundings); at 130 it is rounded once, directly to ticks. Example: `time(7) '00:00:00.0016666'` becomes `.003` below 130 (ms = 2, ticks = 1) and `.000` at 130.

```
SELECT CAST(CAST('23:59:59.9999999' AS time(7)) AS datetime2(0));
-- below 130: 1900-01-01 23:59:59
-- 130+     : 1900-01-02 00:00:00
```

**Static:** Yes for type and scale; only values within half a unit of midnight, or within the double-rounding window, are affected.

**Do this:** Round the time explicitly to the target precision before attaching a date.

<a id="datepart"></a>

#### `DATEPART` millisecond, microsecond, nanosecond on datetime \[Result\]

**Trigger:** `DATEPART(millisecond | microsecond | nanosecond, x)` (and `ms`, `mcs`, `ns`) where `x` is `datetime`.

**Change:**

```
f = t mod 300                      -- ticks within the second
millisecond   below 130: nearest(10f / 3)      130+: floor(10f / 3)
microsecond   below 130: (legacy ms) * 1000     130+: floor(10,000f / 3)
nanosecond    below 130: (legacy ms) * 10^6     130+: floor(10^7 f / 3)
```

| Part | f = 1 (.003) | f = 2 (.007) | f = 299 (.997) |
| --- | --- | --- | --- |
| millisecond | 3 / 3 | 7 / 6 | 997 / 996 |
| microsecond | 3000 / 3333 | 7000 / 6666 | 997000 / 996666 |
| nanosecond | 3000000 / 3333333 | 7000000 / 6666666 | 997000000 / 996666666 |

So `DATEPART(millisecond, dt)` drops by one for every datetime whose tick count mod 3 is 2 (`.007` becomes 6, `.997` becomes 996). Hour, minute, second and every date part are unchanged. `DATEADD` is level independent.

**Static:** Yes: datepart and operand type.

**Do this:** `DATEPART(millisecond, CAST(dt AS datetime2(3)))` returns the pre-130 value at every level (scale 3 conversion is level independent); `DATEPART(microsecond, CAST(dt AS datetime2(3)))` likewise. Decide which semantics the application needs and write it explicitly.

<a id="datediff"></a>

#### `DATEDIFF` / `DATEDIFF_BIG` in ms, mcs, ns between two datetime values \[Result\]

**Trigger:** Both operands `datetime`, datepart millisecond, microsecond or nanosecond. If either side is another date or time type the calculation is level independent.

**Change:**

```
dd = whole days between the two values, t1, t2 = ticks of day
millisecond  below 130: dd*86,400,000      + trunc((t2 - t1) * 10 / 3)
             130+     : dd*86,400,000      + floor(t2*10/3)     - floor(t1*10/3)
microsecond  below 130: dd*86,400,000,000  + trunc((t2 - t1) * 10 / 3) * 1000
             130+     : dd*86,400,000,000  + floor(t2*10,000/3) - floor(t1*10,000/3)
nanosecond   below 130: dd*86,400*10^9     + trunc((t2 - t1) * 10 / 3) * 10^6
             130+     : dd*86,400*10^9     + floor(t2*10^7/3)   - floor(t1*10^7/3)
```

Example on the same day: from `.003` (t1 = 1) to `.010` (t2 = 3) is 6 ms below 130 and 7 ms at 130. From `.000` to `.007` is 6 at both. Second and coarser units are level independent.

**Static:** Yes: both operand types exactly `datetime`, datepart, level.

**Do this:** Convert both operands to the same `datetime2(n)` when sub-second differences matter.

<a id="dt-int"></a>

#### datetime converted to an integer type: the noon window \[Result\]

**Trigger:** `CAST(dt AS int | bigint | smallint | tinyint)` (the result is the day number, rounded at noon).

**Change:** Below 130 the value rounds up to the next day from tick 12,959,999 (`11:59:59.997`). At 130 it rounds up from exactly noon for dates from 1900-01-01 on, and for earlier (negative) days only after noon (`12:00:00.003`), i.e. half away from zero. Differences: a value at `11:59:59.997` (any date), and a pre-1900 value at exactly noon.

**Static:** Yes for the shape; the affected values are rare.

**Do this:** Use `CAST(dt AS date)` or `DATEDIFF(day, 0, dt)` for the day number.

<a id="dt-numeric"></a>

#### datetime and smalldatetime converted to decimal, numeric, money, smallmoney \[Data loss\]

**Trigger:** `CAST(dt AS decimal(p,s))`, `numeric`, `money`, `smallmoney` (the result is days plus fraction of a day).

**Change:** Below 130 the value goes through a double: `days + t / 25,920,000.0`, then a double-to-decimal conversion that keeps at most 17 significant digits. At 130 it is exact: `N * 10^s / 25,920,000` with `N = days * 25,920,000 + t` (for smalldatetime `(days * 1440 + minutes) * 10^s / 1440`), rounded half away from zero. Differences appear at exact ties (the first at scale 4, for `t mod 2592 = 1296`; money and smallmoney have the same four-decimal ties) and at high scale (about 12 and above), where the old path produces binary noise followed by zeros.

**Static:** Yes for the shape; the values are ties or high scales only.

<a id="float-decimal"></a>

#### float and real converted to decimal or numeric \[Data loss\]

**Trigger:** `CAST(f AS decimal(p,s))`, implicit conversion on insert or assignment from `float`/`real` to `decimal`/`numeric`.

**Change:** Below 130 at most 17 significant digits survive; further digits are generated by repeated double multiplication and then rounded, and the remaining scale is padded with zeros. At 130 the value is exactly `round_half_up(|x| * 10^s)` computed from the double's exact binary value, with the sign restored, then range-checked against the target precision.

| Expression | below 130 | 130+ |
| --- | --- | --- |
| `CAST(CAST(0.1 AS float) AS decimal(38,20))` | `0.10000000000000000000` | `0.10000000000000000555` |
| `CAST(1e0/3 AS decimal(38,20))` | `0.33333333333333331000` | `0.33333333333333331483` |
| `CAST(CAST(0.1 AS float) AS decimal(38,17))` | `0.10000000000000000` | `0.10000000000000001` |
| `CAST(CAST(43830.1234567 AS float) AS decimal(38,15))` | `43830.123456699999000` | `43830.123456699999224` |

Both columns are observed values (levels 120 and 130 on SQL Server 2025); the exact rule matches the 130 column.

**Static:** Yes: source float or real, target decimal with a scale large enough to expose digits past the 17th significant digit.

**Do this:** Round explicitly to the scale the business needs (`ROUND(f, 6)`) before converting, or keep exact values in `decimal` end to end.

<a id="float-money"></a>

#### float to money, and float, numeric or money to datetime \[Result\]

- **float/real to money/smallmoney**: below 130 `x * 10000 ± 0.5` is computed in double and then converted (rounding a product that is already rounded); at 130 the exact binary value times 10000 is rounded half away from zero. Differs only at the last decimal for values whose double product lands near .5.
- **float to datetime / smalldatetime**: below 130 the day is the truncated integer part and the time is `(frac * 25,920,000)` truncated (1440 minutes for smalldatetime); at 130 the exact value is rounded half away from zero to a tick (or minute). A float day fraction that falls between ticks moves by up to one tick (3.3 ms) or one minute.
- **numeric, money, smallmoney to datetime / smalldatetime**: below 130 through a double and then the float rule; at 130 exact fractions.
- **float to real**: below 130 magnitudes below 1.1754943508e-38 are flushed to 0; at 130 they become denormals. Not a realistic input.
- **datetime, smalldatetime, money, smallmoney, decimal to float or real**: double arithmetic below 130 versus a single correctly rounded result at 130. At most one unit in the last place, and for money only above about 900 billion; not worth a rule.

Static: yes for the shapes; the values affected are edge cases.

<a id="smallmoney"></a>

#### `smallmoney * smallmoney` returns the wrong sign for tiny products \[Result\]

**Trigger:** Multiplication where both operands are `smallmoney`.

**Change:**

```
p = a * b                     -- raw values, i.e. value * 10,000
q = trunc(p / 10,000); r = p - q * 10,000
if |r| >= 5,000:              -- needs rounding
    below 130: q = q + (q >= 1 ? 1 : -1)
    130+     : q = (p > 0 and q = 0) ? 1 : q + (q >= 1 ? 1 : -1)
```

For a positive product between 0.00005 and 0.0001 the old code returns `-0.0001`. `CAST(0.0100 AS smallmoney) * CAST(0.0099 AS smallmoney)` is `-0.0001` below 130 and `0.0001` at 130; so is `0.0100 * 0.0050`. `0.0100 * 0.0049` is 0 at both, `-0.0100 * 0.0099` is `-0.0001` at both. `money * money` and all divisions are level independent.

**Static:** Yes: both operand types smallmoney.

**Do this:** Multiply in `decimal(19,4)` or `money`.

<a id="convert-null-style"></a>

#### `CONVERT` with a NULL style returns NULL \[Result\]

**Trigger:** `CONVERT(type, x, style)` or `TRY_CONVERT(type, x, style)` where the style is a literal `NULL` or a variable, parameter or column that is NULL at run time. `CAST` and implicit conversions have no style and are unaffected.

**Change:** Below 130 a NULL style is ignored and the conversion proceeds as if no style had been given. At 130 the result is NULL. This applies to the conversions between the numeric family (`tinyint`, `smallint`, `int`, `bigint`, `bit`, `decimal`/`numeric`, `real`, `float`, `money`, `smallmoney`), from `datetime`/`smalldatetime` to the numeric family and to `date`, from `date` to `datetime`/`smalldatetime`, from `varchar`/`nvarchar`/`varbinary`/`timestamp` to the numeric family, from strings and `varbinary` to `uniqueidentifier`, from numeric, money and date/time types to `binary`/`varbinary`, and every conversion to `decimal`/`numeric`.

Not affected (NULL at every level): conversions *to* `char`/`varchar`/`nchar`/`nvarchar`, to `date`/`time`/`datetime2`/`datetimeoffset`/`datetime`/`smalldatetime` from strings or numbers, from strings to `binary`/`varbinary`, to `timestamp`, from `sql_variant`.

```
SELECT CONVERT(int, '5', NULL);          -- below 130: 5     130+: NULL
SELECT CONVERT(varchar(10), 5, NULL);    -- NULL at every level
```

A literal convert to the same type is folded away below 130 and kept at 130, so it also returns NULL. Batch-mode execution sees the NULL style the same way: over a clustered columnstore table of 200,000 rows with a NULL style column, `SUM(CONVERT(int, s, st))` grouped by `s` runs in batch mode at 130 and returns NULL (with `COUNT(CONVERT(int, s, st))` 0) and gives the same result in row mode under `DISALLOW_BATCH_MODE`; at 120 (row mode) it returns 1,000,000 and a count of 200,000. Binary to string with a NULL style is NULL at 120 and 130 (`CONVERT(varchar(20), binary_value, NULL)`), in line with the not-affected list above. An explicit style `-1` for binary to string is error 9809 at both levels (`The style -1 is not supported for conversions from varbinary to varchar.`, and the same text with `nvarchar`); styles 0, 1 and 2 are accepted at both levels (style 0 returns the bytes as characters, style 1 the text form with a `0x` prefix, style 2 the text form without it).

**Static:** Yes for a literal NULL style and the type pair; partial for a nullable variable, parameter or column style.

**Do this:** Use `ISNULL(@style, 0)` or drop the style argument.

<a id="string-bit"></a>

#### String to bit and string to decimal accept leading blanks and a sign \[Error\]

`CAST(' 1' AS bit)` and `CAST('-1' AS bit)` raise a conversion error below 130. At 130 leading blanks are skipped, a single `+` or `-` sign is skipped together with blanks after it (the sign is discarded, so `'-1'` gives 1), any other non-digit is an error, and the value is 1 when any digit is non-zero (the text `true`/`false` is matched case-insensitively at every level, and so is the non-zero rule). An empty string gives 0 at every level; a sign-only string gives 0 at 130. Trailing blanks are always trimmed. For string to `decimal`/`numeric`, blanks after the optional sign are skipped at 130 and not below. These turn an error into a value; they do not silently change a value that worked before.

Observed values at level 120 and at level 130 (`CAST(... AS bit)` unless stated):

| Input | 120 | 130 |
| --- | --- | --- |
| `' 1'`, `'-1'`, `'+ 1'` | error 245 (`Conversion failed when converting the varchar value ' 1' to data type bit.`) | 1 |
| `'-'` | error 245 | 0 |
| `' true'` | error 245 | 1 |
| `'true'`, `'True'`, `'tRuE '`, `'false'`, `'FALSE'` | 1, 1, 1, 0, 0 | 1, 1, 1, 0, 0 (true and false are accepted below 130 too) |
| `''`, `'00'`, `'0010'` | 0, 0, 1 | 0, 0, 1 |
| `'+true'`, `'truex'`, `'1x'` | error 245 | error 245 (a sign is not accepted before the text form) |
| `CAST('- 1.5' AS decimal(10,2))` | error 8114 (`Error converting data type varchar to numeric.`) | -1.50 |
| `CAST('+ 1.5' AS decimal(10,2))` | error 8114 | 1.50 |
| `CAST(' 1.5' AS decimal(10,2))`, `CAST('-1.5' AS decimal(10,2))` | 1.50, -1.50 | 1.50, -1.50 (leading blanks and a sign directly before the digits already work below 130) |

<a id="round-bigint"></a>

#### `ROUND(bigint, length ≤ -20)` \[Error\]

Below 130 an arithmetic overflow error; at 130 the result is 0. For lengths -19 to -1 both levels compute the same integer rounding (half up on the magnitude). There is no double-precision path and no loss of low-order bits at either level.

<a id="float-string"></a>

#### No change: float and real to string

Ordinary `CAST(float AS varchar)` output is the same at every level; the format depends only on the style. The only level-dependent rendering is the value quoted inside a string-truncation error message (17 significant digits at 130, 16 below).

<a id="l130-persisted"></a>

### Persisted values and DBCC

- Every change above is evaluated when the expression is evaluated. Persisted computed columns, indexes on computed columns, filtered-index membership and indexed-view rows keep the value computed when the row was written; raising the level does not recompute them. The same expression can therefore hold old-rule and new-rule results inside one index or view.
- CHECK constraints are evaluated per DML statement; existing rows are not re-validated.
- After the move, `DBCC CHECKDB`, `CHECKTABLE` and `CHECKCONSTRAINTS` recompute those expressions with the 130 rules and report a mismatch for any value stored under the old rules.
- Before the move, with trace flag 139 enabled globally, the same DBCC commands evaluate with the 130 rules on a database still below 130. That is the way to find affected persisted data ahead of time. The extended event `data_purity_checks_for_dbcompat_130` fires where the corrected semantics are evaluated.
- Affected expressions: datetime to datetime2/time/datetimeoffset with scale 4..7; time to a type with a date at the midnight carry; datetime to integer types; DATEPART and DATEDIFF in ms/mcs/ns on datetime; datetime to decimal/numeric/money/smallmoney; float/real to decimal; smallmoney multiplication.
- Determinism and persistability of these expressions do not change with the level.

<a id="l130-seek"></a>

### Seeks through conversions

<a id="convert-style-seek"></a>

#### A column wrapped in `CONVERT` with a style is no longer seekable \[Plan\]

**Trigger:** A predicate on `CONVERT(type, col, style)` (three arguments) that was seekable below 130 because the conversion preserves order and equality, for example `WHERE CONVERT(datetime2(7), dt_col, 121) = @x`.

**Change:** At 130 a conversion with an explicit style argument is never treated as seekable: the index seek becomes a scan with a residual predicate. The same conversion without a style (`CONVERT(datetime2(7), dt_col)`) is unaffected.

**Static:** Yes.

**Do this:** Drop the style on non-string conversions, or move the conversion to the other side of the comparison.

<a id="mixed-seek"></a>

#### datetime / datetime2 key seeks keep their seek predicate

A type mismatch between datetime and datetime2 or datetimeoffset never turns a seek into a scan on its own, at either level. Equality keeps an exact seek with no residual. At 130, a range (`< <= > >=`) on a datetime2 key compared with a datetime value (or the reverse) seeks on a widened range; below 130 the cast lands on the value and the seek has a single start bound. Memory-optimized tables keep exact ranges.

Observed showplan for `WHERE d2 > @v` with `d2` the `datetime2(3)` clustered key and `@v` a `datetime` variable. At 120: a single Clustered Index Seek whose start range is `GT CONVERT_IMPLICIT(datetime2(3),[@v],0)`. At 130: a Nested Loops over a Constant Scan whose Compute Scalar produces two range bounds with `GetRangeWithMismatchedTypes([@v],NULL,(6))`, feeding a Clustered Index Seek with a `GT` start range on the first bound and an `LT` end range on the second bound (`[Expr1003]` and `[Expr1004]`); there is no separate residual `Predicate` on the seek in the plan XML. The same shape appears for a `datetime` column against a `datetime2(7)` literal (the literal appears as `GetRangeWithMismatchedTypes(CONVERT(datetime2(7),[@1],0),NULL,(6))`) and for a `datetime2` key against a `datetime` literal. Equality (`d2 = @v`) keeps a Clustered Index Seek with an `EQ` seek key `[@v]` and no Constant Scan, at 130.

<a id="l130-plan"></a>

### Plan shape and performance at 130

<a id="parallel-insert"></a>

#### Parallel `INSERT ... SELECT` \[Plan\]

**Trigger:** `INSERT INTO target WITH (TABLOCK) SELECT ...` (or a target the session has exclusive access to, such as a local temporary table) where the target is a heap or a clustered columnstore with no nonclustered index, and has no trigger.

**Change:** Below optimizer level 130 the insert operator is always serial. From 130 it can run in parallel.

**Exits:** Direct comparison: the level hint moves it, the hotfix switch and trace flag 4199 do not.

**Static:** Yes for eligibility: hint, target kind, indexes and triggers come from the text and the catalog.

**Do this:** Nothing to change in code; it improves by itself after the move.

<a id="batch-130"></a>

#### Batch-mode sort and window aggregates \[Plan\]

Below 130 a sort cannot run in batch mode and window aggregates have no batch-mode implementation, so a batch-mode plan over a columnstore switches back to row mode for them. Both are direct comparisons on the optimizer level (hint honoured, hotfix not). Columnstore batch-mode eligibility as a whole also changes at 130 (gated). Static: partial; the columnstore and the operator shape are visible, the final execution mode is cost-based.

<a id="fk-plan"></a>

#### Foreign-key check plan \[Plan\]

Below 130 DML on a table referenced by foreign keys is not eligible for the newer referential-check plan. This is a direct comparison. From 130, DML on a table that is referenced by more than 253 foreign keys gets one `Foreign Key References Check` operator (showplan element `ForeignKeyReferencesCheck` with `ForeignKeyReferencesCount` and one `ForeignKeyReferenceCheck` child per referencing key) instead of one join branch per foreign key.

Observed on a parent table referenced by 300 child tables, each with an index on the referencing column. At level 120, `DELETE` and `UPDATE` of parent rows produced plans with one join branch per foreign key (summed over the three statements tried, under three Assert operators: 298 Nested Loops, 594 Merge Join and 595 Index Scan operators), and creating the 300 foreign keys at level 120 succeeded. At level 130 the same statements gave a single Foreign Key References Check operator with `ForeignKeyReferencesCount="300"`. With 254 referencing keys the 130 plan still used the operator (`ForeignKeyReferencesCount="254"`) and the 120 plan had 253 Nested Loops; with 253 referencing keys, and with 150, 10 and 3, the plans at 120 and 130 were the same per-key join plan (253 Nested Loops at 253 keys). A parent with one referencing key gives the same Assert, Nested Loops and Index Seek plan at 120 and 130 for delete, update and insert statements.

<a id="stats-130"></a>

#### Statistics maintenance \[Plan\]

- **Automatic update threshold**: below 130 the classic threshold (20 percent of rows plus 500) applies unless trace flag 2371 is on; from 130 the sublinear threshold applies to large tables. Static: level plus table size from the catalog.
- **Parallel sampled statistics** are used from 130.
- **Automatic statistics update on memory-optimized tables** is on from 130 and off below.
- The internal queries the statistics manager runs execute at the latest level regardless of the database level.

<a id="gated-130"></a>

#### Optimizer and estimator refinements gated at 130 \[Estimate\] \[Plan\]

These follow the gated rule (level 130 or the hotfix switch) and apply in whichever estimator the shared code serves. All depend on statistics or costs; they explain plan changes after the move but cannot be predicted per statement.

- **Semi joins** (`EXISTS`, `IN (subquery)`): a one-sided selectivity calculation is used when one column of an input is in the predicate, and a distinct-count estimate that is only an upper bound is kept as a bound instead of being replaced.
- **Anti semi joins** (`NOT EXISTS`, `NOT IN`, `LEFT JOIN ... IS NULL`): the surviving fraction is computed as "false or unknown" instead of swapping the true and false parts, so NULLs in nullable join columns are counted differently. A constant anti-join condition (`ON 1 = 0`) keeps fraction 1.0 at 130 where the old code stored its complement. End-to-end, on tables of 10,000 rows (`l`) and 5,000 rows (`r`) with 30 and 20 percent NULLs in the join columns and statistics on both: `NOT IN (SELECT k FROM r)` is estimated at 10,000 rows at 120 and 4,273.5 rows at 130 with the new estimator (the true result is 0 because `r.k` contains NULLs), and `NOT IN (SELECT k FROM r WHERE k IS NOT NULL)` at 10,000 and 4,301.99 rows. The legacy estimator gives 1,900.02 and 3,887.5 at both levels. `NOT EXISTS` (6,887.5 legacy, 6,515 new), `LEFT JOIN ... WHERE r.id IS NULL` (3,558.15 legacy, 276.071 new), `EXISTS` (3,112.5 legacy, 3,485 new), and the constant forms `NOT EXISTS (... WHERE 1 = 0)` and `LEFT JOIN ... ON 1 = 0 ... WHERE r.id IS NULL` (10,000 rows) did not change between 120 and 130 in either estimator.
- **UNION** (distinct) gets a lower bound on its estimate in the legacy estimator.
- **Spatial join** without spatial statistics: the guess becomes `min(selectivity from sqrt(cardinality), equality guess)` instead of the fixed equality guess.
- **Expression-to-expression join** (`ON f(a.x) = g(b.y)`) without statistics: a guess-comparison join calculation replaces the simple-join one.
- **Function or expression predicate without a histogram**: the new estimator uses the fixed comparison guess (0.1 for equality) instead of a distinct-count estimate.
- **Filtered statistics**: the comparison interval is passed when asking whether a histogram exists, so filtered statistics covering the interval can be used. Observed with filtered statistics on `a WHERE b = 1` (10,000 of 100,000 rows): `a = 3 AND b = 1`, `a < 5 AND b = 1`, `a BETWEEN 2 AND 4 AND b = 1` and `a > 3 AND b = 1` use the filtered histogram (1,429, 5,714, 4,286 and 5,715 rows, equal to the actual counts) at 120 and at 130 with both estimators, and a value outside the filtered histogram (`a = 50 AND b = 1`) is estimated at 1 row everywhere. The one difference found is in how the filtered result is combined with a further predicate under the new estimator: `a = 3 AND b = 1 AND id > 5` is 782.696 rows at 120 and 428.7 rows (1,429 times 0.3) at 130; the legacy estimator gives 428.7 at both levels.
- **AND of interval and point predicates**: an interval-collection calculation is always built when interval conjuncts exist.
- **LIKE in a join context** uses `1 / min(left rows, right rows)` instead of the fixed LIKE guess (also with trace flag 4131); LIKE on a column with a histogram falls back to the fixed guess in fewer cases.
- **DATEDIFF against a date constant** with a histogram: the operands used to rebuild the boundary value are swapped relative to below 130, giving the opposite sign. No estimate difference between 120 and 130 was observable on the shapes tried: on a 20,000-row table with a histogram on a datetime column, `DATEDIFF(day, d, @date_constant) < 30`, `<= 30`, `= 30`, `> 100`, `BETWEEN 0 AND 30`, `DATEDIFF(month, ...) < 3` and the operand-reversed `DATEDIFF(day, constant, d) < 30` gave identical estimates at 120 and 130 in both estimators. The new estimator tracked the actual counts closely (for example 10,577.5 against 10,580 actual rows, 627.5 against 620) and the legacy estimator used its fixed guesses (6,000 rows for a range, 1,800 for BETWEEN, 1,681.79 for equality).
- **Exploration**: a correlated join or apply can be pushed into the branches of a `UNION ALL`; an extra outer-join reordering alternative is produced (also with trace flag 4121); spool alternatives can be vetoed (also with trace flag 4115); a larger rule set is available for generating apply under forced join hints; predicates against recursive CTEs can be pushed further.
- **Costing**: near-equal row-goal costs are compared with a closeness percentage instead of exact equality; extra exchange placement around a parallel merge join; extra loop-join costing for correlated nested loops with unbound parameters; a sort is no longer considered useful for an apply's outer side when the child is estimated at 50 rows or fewer.

<a id="l140"></a>

## 130 → 140

<a id="interleaved"></a>

#### Interleaved execution for multi-statement table-valued functions \[Plan\] \[Estimate\]

**Trigger:** A multi-statement table-valued function (MSTVF) referenced in `FROM`.

**Change:** Below 140 the function's output gets a fixed guess: 1 row with the legacy estimator, 100 rows with the new one. From 140 the optimizer can pause, run the function, and compile the rest of the statement with the real row count. The fixed guess typically produces nested loops and small memory grants on legacy (spills), and still under-estimates on the new estimator.

**Exits:** `USE HINT('DISABLE_INTERLEAVED_EXECUTION_TVF')`, database scoped configuration `INTERLEAVED_EXECUTION_TVF = OFF`; the level hint moves it.

**Static:** Yes: object type from the catalog and the level; the size of the gap depends on the function's real output.

**Do this:** Nothing for the plan; it improves after the move. Replacing the MSTVF with an inline table-valued function is better at every level.

<a id="ncci-dml"></a>

#### DML on a table with a nonclustered columnstore index \[Plan\]

Below 140 every nonclustered columnstore index on the DML target is maintained by its own separate, wide delete and insert branch. From 140 it is treated like a rowstore index: it can be maintained by the table's own DML operator (narrow plan) and is separated only by the usual rules (unaligned partitioning, computed columns, large objects, a per-row cost test around 250 rows). Direct comparison: hint honoured, hotfix not. Global trace flag 10223 turns the narrow plan off. Static: yes for the target having such an index. Observed on a table with a clustered primary key, a nonclustered rowstore index and a nonclustered columnstore index: at 130 each statement has a separate `Index Delete`, `Index Update` or `Index Insert` operator for the columnstore index on top of the Clustered Index Delete, Update or Insert operator (which lists the rowstore index), and updates add a `Split` and a `Filter`; at 140 the single Clustered Index Delete, Update or Insert operator lists both the columnstore and the rowstore index, with no separate Index operator, no Split and no Filter. This held for single-row and for multi-row (3,000 and 5,000 row) deletes, updates and inserts, including `INSERT ... SELECT`.

<a id="srid"></a>

#### Spatial index secondary filter: SRID check per row \[Plan\]

When a spatial index is used for a spatial method predicate, the secondary filter also checks that both values have the same SRID. Below 140 that check converts both spatial values to `varbinary(max)` and compares their first four bytes, for every row that passes the index filter. From 140 (or with the hotfix switch) the SRIDs are compared directly without the conversion. Static: yes (spatial index plus a spatial method predicate). Magnitude is modest. Observed for `WHERE g.STIntersects(@q) = 1` on a geometry column with a spatial index: the plan contains a Filter whose predicate is `CASE WHEN [Expr1003] > (2) THEN ... ELSE g.STIntersects(@q) END`. At 130 the THEN branch is `substring(CONVERT_IMPLICIT(varbinary(max),g,0),(0),(4)) = substring(CONVERT_IMPLICIT(varbinary(max),@q,0),(0),(4))`. At 140, and at 130 with `USE HINT('ENABLE_QUERY_OPTIMIZER_HOTFIXES')`, it is `SridMatch(g,@q)` with no conversion; the rest of the plan (the spatial index seek, hash aggregate and nested loops) is identical.

<a id="mgf-batch"></a>

#### Batch-mode memory grant feedback \[Plan\]

Batch-mode plans get memory grant feedback from level 140 (with `BATCH_MODE_MEMORY_GRANT_FEEDBACK` on; `DISABLE_BATCH_MODE_MEMORY_GRANT_FEEDBACK` hint). Run-time behaviour; only the eligibility is static.

<a id="gated-140"></a>

#### Refinements gated at 140 \[Estimate\] \[Plan\]

- Bitmap filters pushed through a nested-loops join or apply are costed with the unassigned-selectivity rule instead of halving a negative selectivity.
- `UNION ALL` under a row goal (`TOP`, `EXISTS`, `FAST n`): the branch with the smallest estimate is placed first, so early termination happens sooner.
- A collapsed statistics collection asks its child for a distinct count and takes the minimum, instead of returning 0 (floored to 1); affects grouped subqueries. On the new estimator the correlated multi-column density path for distinct counts applies from 140.
- Row counts of a table with a columnstore index subtract deleted rows.
- Implied join predicates are added to semi-join estimates (also at 130 under a feature switch).
- Project pull-up normalization takes an extra path; several histogram translation, distinct-context, range-conversion and constraint fix-up steps branch at 140.
- Incremental statistics on partitioned tables can change their sampling rate when persisted.

<a id="l150"></a>

## 140 → 150

<a id="tv-deferred"></a>

#### Table-variable deferred compilation \[Plan\] \[Estimate\]

**Trigger:** A statement that reads a table variable.

**Change:** Below 150 the statement is compiled before the table variable is filled and the table variable is estimated at 1 row, with either estimator. From 150 compilation is deferred to first execution and the real row count is used.

**Exits:**

```
deferred = (optimizerLevel >= 150                 -- raw statement level hint if present,
                                                 -- else module / database level
             or trace flag 11034                  -- any level; global or session
             or USE HINT('FORCE_DEFERRED_COMPILATION_TV'))
       and not USE HINT('DISABLE_DEFERRED_COMPILATION_TV')
       and DEFERRED_COMPILATION_TV is not OFF     -- database scoped configuration
       and global or session trace flag 11033 is not on (it turns the level path off)
```

FORCE does not override DISABLE or the database scoped configuration. The hotfix switch has no effect. Neither hint can be set as a Query Store hint.

**Static:** Yes.

**Do this:** Nothing after the move. Before it, a temporary table, `OPTION (RECOMPILE)` or the FORCE hint gives a real count.

<a id="udf-inlining"></a>

#### Scalar UDF inlining \[Plan\]

**Trigger:** A call to an inlineable T-SQL scalar function.

**Change:** Below 150 every call is executed per row and forces the plan serial. From 150 the function body is inlined into the calling query.

**Exits:** The level is the module or database level, replaced by the statement's `QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_n` read directly (even when trace flag 11041 disables the hint elsewhere, and without the 170 availability check). The hotfix switch does not enable it. Off with `TSQL_SCALAR_UDF_INLINING = OFF`, `WITH INLINE = OFF` on the function, or `USE HINT('DISABLE_TSQL_SCALAR_UDF_INLINING')` (not settable through Query Store).

**Static:** Yes: function body inlineability and level.

**Do this:** Check that inlined functions still return what the code expects; inlining changes plans, not function semantics.

<a id="session-context"></a>

#### `SESSION_CONTEXT` no longer forces a serial plan \[Plan\]

Below optimizer level 150 a statement that calls `SESSION_CONTEXT` is not parallelizable. From 150 it is. Direct comparison: hint honoured, hotfix not. Trace flag 11042 (global, session or `QUERYTRACEON`) forces the serial plan again at any level; it is not a way to get parallelism below 150. Static: yes.

<a id="bmor"></a>

#### Batch mode on rowstore \[Plan\]

From optimizer level 150 a query over rowstore tables can use batch-mode operators (direct comparison, no hotfix). Off with `BATCH_MODE_ON_ROWSTORE = OFF` or trace flag 11080; per statement `DISALLOW_BATCH_MODE` / `ALLOW_BATCH_MODE`. Whether batch mode is chosen is decided by cost-based heuristics, so only eligibility is static. Adaptive joins have no level test of their own; they reach rowstore queries through this path.

<a id="mgf-row"></a>

#### Row-mode memory grant feedback \[Plan\]

Armed from optimizer level 150 (direct comparison). Off with `ROW_MODE_MEMORY_GRANT_FEEDBACK = OFF`, `DISABLE_ROW_MODE_MEMORY_GRANT_FEEDBACK`, or global trace flag 9409. Run-time behaviour.

<a id="tablesample"></a>

#### `TABLESAMPLE (100 PERCENT)` with `TABLOCK` \[Plan\]

Below 150, a table (not a clustered columnstore) read with `TABLESAMPLE` at exactly 100 percent together with a `TABLOCK` hint can only be implemented as a scan of the base structure (heap or clustered index); the optimizer may not pick a narrower nonclustered index scan. From 150 it can. Niche; static from text. The restriction was not reproduced: on a clustered table and on a heap, each with a narrower nonclustered index, `TABLESAMPLE (100 PERCENT)` with `TABLOCK` (also `TABLESAMPLE SYSTEM`, `TABLOCKX`, `99.999 PERCENT`, `3000 ROWS` and without any hint) was planned as a scan of the narrow nonclustered index at both 140 and 150, and only `INDEX(0)` forced the base structure. The statement as written above is therefore not established on SQL Server 2025 and should not be relied on as a finding.

<a id="gated-150"></a>

#### Refinements at 150 \[Estimate\] \[Plan\]

- Bitmap selectivity propagation excludes the table reached through a key lookup.
- The semi-join selectivity patch (applied below 150 when the semi selectivity is below the input rows) is no longer applied.
- NULL is mapped into histogram intervals when translating estimator intervals; histogram comparisons handle bounds differently.
- Predicates implied by OR terms that share conjuncts are derived, which can add a seekable predicate.
- Foreign-key checks: when several indexes qualify, an earlier candidate is kept instead of the last match.
- Exchange placement over few outer rows uses a threshold of DOP × 9,000 rows.
- Spool input required serial for Halloween or plan-forcing spools; table functions can be pushed below joins; equijoin predicates are manufactured in more cases; bitmap pushdown to children is allowed more widely (the last three are direct comparisons).
- A single rowstore table with no columnstore no longer gets the batch-mode CPU discount (direct comparison).
- Fewer recompilations for temporary tables in modules.

<a id="trunc-msg"></a>

#### String truncation message \[Error\]

From 150, with `VERBOSE_TRUNCATION_WARNINGS = ON`, a truncating insert or update raises message 2628 naming the table, column and value instead of 8152. The statement fails at every level; only the text changes.

<a id="l160"></a>

## 150 → 160

<a id="psp"></a>

#### Parameter sensitive plan optimization (PSP) \[Plan\]

**Trigger:** A parameterized statement (procedure, `sp_executesql`, prepared statement) with an equality predicate between a column with a skewed histogram and a parameter.

**Change:** From optimizer level 160 (direct comparison; hint honoured, hotfix not) the statement can get a dispatcher with up to three plan variants chosen by the parameter's value range. Below 170 only `SELECT` statements are eligible.

**Exits:** Checked in this order; the first that applies skips PSP:

1. Running in master, model, msdb or the resource database; in tempdb (eligible only at 170); a temporary stored procedure executed from a user database.
2. Internal or system-generated statements.
3. Text length. Observed byte accounting at level 160 on an otherwise eligible parameterized statement: through `sp_executesql` the statement text and the parameter declaration count together, in UTF-16 (2 bytes per character); the statement keeps the dispatcher up to 15,995 characters in total (a 15,989-character statement with the 6-character declaration `@k int`) and loses it from 15,996 characters in total (31,992 bytes); a longer parameter declaration lowers the statement limit by exactly its extra length. For a stored procedure the text of the whole `CREATE PROCEDURE` counts, wherever the padding sits (before the statement, inside it or after it): the procedure keeps PSP up to 15,996 characters and loses it at 15,997. An `OPTION` clause (`MAXDOP`, `QUERYTRACEON 4199`, `USE HINT('ENABLE_QUERY_OPTIMIZER_HOTFIXES')`) neither blocks PSP on a short statement nor lifts the length limit on a long one. A separate 64,000-byte batch limit was not observable: the 32,000-byte limit already applies to the whole module text.
4. Natively compiled module.
5. Auto-parameterized ad hoc text (simple or forced parameterization).
6. `USE HINT('DISABLE_PARAMETER_SENSITIVE_PLAN')`; this is the only accepted spelling, `DISABLE_PARAMETER_SENSITIVE_PLAN_OPTIMIZATION` is rejected (observed). This hint does not affect optional parameter optimization.
7. `OPTION (RECOMPILE)` on the statement, or a procedure created `WITH RECOMPILE`.
8. `DISABLE_PARAMETER_SNIFFING` hint, `PARAMETER_SNIFFING = OFF`, trace flag 4136.
9. A statement kind that cannot be recompiled; a plan that is not cacheable.
10. The statement reads or writes a table variable or a table-valued parameter.
11. CLR objects; a multi-statement or CLR streaming table-valued function (inline TVFs are expanded and do not count); four-part names, `OPENQUERY`, `OPENROWSET`; full-text predicates; an `OUTPUT` parameter written by the statement; a plan guide or forced plan; the body of a non-inlined scalar function.
12. An unsupported statement kind; no parameter referenced.
13. **Any local variable referenced anywhere in the statement** (not only in the compared predicate). A query over a system-versioned table with `FOR SYSTEM_TIME` does not block PSP (observed).
14. `PARAMETER_SENSITIVE_PLAN_OPTIMIZATION = OFF` (checked before all of these).

Then predicate selection: only `=` and null-safe equality between a base-table column and a parameter (inequalities, ranges, `LIKE`, `BETWEEN`, `IN` never qualify; a predicate directly under an `OR` does not qualify); the parameter type must equal the column type, or be a string no longer than the column, or convert safely without converting the column (a parameter that forces `CONVERT_IMPLICIT` on the column cannot qualify); an implicit or explicit conversion of the parameter itself is fine; a histogram must exist on the column; the filtered row count (the table's rows after the other, non-parameter predicates) must be large enough; the ratio of the largest to the smallest histogram bucket frequency must be large enough; at most three predicates are kept, the most skewed first, at most one per table below 170.

Observed thresholds on real plans at level 160 and above:

- Skew: a dispatcher appears at a max/min bucket ratio of 100,000 and none at 10,000 or below. The exact threshold between those two values is not pinned. A table of 400,000 rows split 400,000:2 gets a dispatcher; 300,000 rows split 300,000:3 does not.
- Filtered-row floor: a dispatcher at 150,000 filtered rows or more, none at 100,001 or fewer. The exact floor between those two values is not pinned.

Blocked by hints and types (observed): `OPTIMIZE FOR (@p = literal)`; `OPTIMIZE FOR (@p UNKNOWN)`, and also `OPTIMIZE FOR (@other UNKNOWN)` naming a different parameter (the same statement without the hint gets a dispatcher); a `bigint` parameter compared with an `int` column (the column is converted). Not blocked: `FOR SYSTEM_TIME ALL`, `AS OF` and `BETWEEN` on a system-versioned table; an `int` parameter compared with a `bigint` column.

**Static:** The exits are static. The row floor is decidable from catalog row counts; the skew threshold needs the histogram.

**Do this:** Keep sniffable parameters in the predicate; do not copy them into local variables; do not mix table variables into statements that should benefit.

<a id="window-pushdown"></a>

#### Variable filter pushed below a window function \[Plan\]

A filter on a `PARTITION BY` column that compares with a variable or parameter, applied over a window function (for example a view with `ROW_NUMBER() OVER (PARTITION BY c ...)` queried with `WHERE c = @v`), stays above the window function below 160: every row is ranked before filtering, and an index on `c` cannot be seeked. From 160, or with the hotfix switch, the predicate is pushed below the window function. Static: yes. Fix before the move: `OPTION (RECOMPILE)` turns the variable into a constant, which is pushed at every level.

<a id="or-union"></a>

#### OR index union: 64 arms below 160, 100 from 160 \[Plan\]

An `OR` whose arms can each be seeked can be planned as a union of index seeks. The number of arms (children of the OR node) is limited to 64 below 160 and to 100 from 160 or with the hotfix switch; beyond the limit no index union is generated (unless forced, for example with `FORCESEEK`). An `IN` list is an OR of that many arms. Before the limit is checked, the table's row count must be at least ten times the number of arms unless the union is forced. Observed on a 200,000-row table with single-column indexes on `a` and `b` and arms alternating between `a = const` and `b = const`: at 150, 10 and 64 arms are planned as a union (Concatenation of index seeks, Sort, Nested Loops to a Clustered Index Seek), and 65, 80, 100 and 101 arms are a Clustered Index Scan under a Filter with Parallelism. At 160 the union is kept for 65, 80 and 100 arms and lost at 101 (scan under a Filter). A same-column OR or an `IN` list is merged before the limit applies: `a = c1 OR a = c2 ...` and `a IN (c1, c2, ...)` give the same plan, an index seek on `a` with a key lookup, at 150 and 160 for 64, 65, 100, 101 and 300 values, never a scan. Up to 64 values the seek carries all values as ranges of one Index Seek; from 65 values the values come from a Constant Scan joined by Nested Loops to the seek. An `IN` list combined with an OR on another column behaves differently: `a IN (64 values) OR b = 5` is a scan at 150 and a union of seeks at 160, `a IN (65 values) OR b = 5` is a scan at both levels even at 160, and an IN list on each of the two columns is a scan at both levels (64 and more values each). Static: arm count, indexes and level yes; the row-count condition depends on statistics.

<a id="feedback-160"></a>

#### DOP feedback and cardinality estimation feedback \[Plan\]

Both need level 160, Query Store on, and the database scoped configurations `DOP_FEEDBACK` and `CE_FEEDBACK` (hints `DISABLE_DOP_FEEDBACK`, `DISABLE_CE_FEEDBACK`). They act at run time; a static scan can say only whether a database is eligible.

<a id="other-160"></a>

#### Other 160 changes \[Estimate\] \[Plan\]

- **Batch-mode MIN and MAX** over bounded `char`, `nchar`, `varchar`, `nvarchar`, `binary`, `varbinary` become batch capable at 160, but only with trace flag 9420 on; by default nothing changes. Observed at 160 and at 170 on a clustered columnstore table with no trace flag on (global trace flag list empty, flag 9420 status 0): `SELECT g, MIN(s), MAX(s) ... GROUP BY g` over `varchar` runs the Hash Match aggregate in row mode over a batch-mode scan; with `OPTION (QUERYTRACEON 9420)` the aggregate runs in batch mode, also for `MIN(nvarchar)` and `MAX(varbinary)`; with 9420 and a `QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_150` hint it is row mode again.
- **Linked servers** through non-SQL Server OLE DB providers: below 160 a string constant whose declared type exceeds 4,000 bytes (`varchar(4001)`, `nvarchar(2001)`, any `max` type) keeps the predicate local, so all remote rows are fetched; from 160 the constant's actual length decides. SQL Server providers are unaffected.
- Equality of `$PARTITION` against an unsniffed value uses density instead of the histogram; a `TOP` whose count is NULL is estimated as unknown; the inner side of an apply may run in parallel; a non-sargable pushed-down predicate no longer uses the legacy row-goal path; normalization of `UNION` (distinct), framed window aggregates and correlated `GROUP BY` changes; semi-join pull-up over a join fires only when the column sets do not intersect; subquery removal inside `CUBE` and `ROLLUP`.

<a id="l170"></a>

## 160 → 170

<a id="oppo"></a>

#### Optional parameter plan optimization (OPPO) \[Plan\]

**Trigger:** A catch-all predicate `@p IS NULL OR col = @p` (the null test and the column predicate in either order, the OR may sit inside a larger AND) where `@p` is a real parameter.

**Change:** From optimizer level 170 (direct comparison) the statement can get a dispatcher with variants compiled for "`@p` is NULL" and "`@p` is not NULL", instead of one plan that must serve both.

**Exits:**

- The null test must be `IS NULL` or `IS NOT NULL` on a parameter. A local variable does not qualify; a large-object parameter (`varchar(max)`, `nvarchar(max)`, `varbinary(max)`, `xml`, `text`, `ntext`, `image`) does not qualify.
- `col = ISNULL(@p, col)` and `col = COALESCE(@p, col)` are never matched; they remain catch-all plans at every level.
- The other disjunct is not limited to equality. Observed: `=` and `>` qualify; `<>` does not; `LIKE` qualifies (the plan uses a Constant Scan and a Nested Loops join); operand order does not matter. Parameter types: `varchar` parameter on a `varchar` column qualifies; `nvarchar` parameter on a `varchar` column does not; `bigint` parameter on an `int` column qualifies.
- Size thresholds (observed): the table needs at least 10,000 rows (9,999 does not qualify) and more than 100 distinct values in the column (10,000 rows in groups of 99 qualify, in groups of 100 they do not).
- At most three optional-parameter predicates per statement are optimized: with four optional predicates and all parameters NULL, three become optional predicates and the fourth stays a plain `OR` (observed).
- Every PSP exit except the PSP hint and PSP's database scoped configuration also applies: any local variable in the statement, a table variable or TVP, RECOMPILE, a TVF, CLR, distributed queries, full text, plan guides, scalar function bodies, natively compiled modules, system databases, large text, auto-parameterized text, `PARAMETER_SNIFFING = OFF`, `DISABLE_PARAMETER_SNIFFING`. `FOR SYSTEM_TIME` does not block it: on a system-versioned table of 20,000 rows with 500 distinct values at level 170, `c = @p OR @p IS NULL` through `sp_executesql` gets a dispatcher with and without `FOR SYSTEM_TIME ALL` and `AS OF` (observed).
- Own switches: `OPTIONAL_PARAMETER_OPTIMIZATION = OFF`, `USE HINT('DISABLE_OPTIONAL_PARAMETER_OPTIMIZATION')`; this is the only accepted spelling of the hint. A `QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_160` hint also disables it (observed).
- `OPTIMIZE FOR UNKNOWN` and `OPTIMIZE FOR (@p UNKNOWN)` on that parameter disable it, as do `OPTION (RECOMPILE)` and `DISABLE_PARAMETER_SNIFFING` (observed). Not disabled (observed): `OPTIMIZE FOR (@other UNKNOWN)` on a different parameter, `OPTIMIZE FOR (@p = 5)`, `OPTIMIZE FOR (@p = NULL)` and `DISABLE_PARAMETER_SENSITIVE_PLAN`.
- With the `PARAMETER_SENSITIVE_PLAN_OPTIMIZATION` database scoped configuration off, optional parameter optimization still applies (observed).

**Static:** The shape and every exit are static; whether a dispatcher is actually built depends on estimates.

**Do this:** Below 170, keep `OPTION (RECOMPILE)` or dynamic SQL for catch-all searches. At 170, write the `@p IS NULL OR col = @p` form rather than `ISNULL`/`COALESCE`, and keep local variables out of the statement.

<a id="psp-170"></a>

#### PSP extended to DML and tempdb \[Plan\]

From 170, PSP and OPPO also accept `INSERT`, `UPDATE`, `DELETE` (except Service Broker `RECEIVE`), `MERGE` and `INSERT ... EXEC`, but not DML issued through a cursor and never a cursor `FETCH`; statements running in tempdb become eligible; and PSP keeps one predicate per base-table reference instead of per table, so several parameters against one table can each be selected.

<a id="starjoin"></a>

#### Star-join index strategy under HASH or MERGE join hints \[Plan\]

Below 170, when join hints forbid loop joins (`OPTION (HASH JOIN)`, `MERGE JOIN`), the star-join index-strategy rules stay enabled and can still produce an index-lookup star plan. From 170 they are removed together with the apply rules (direct comparison, no hotfix). Fact-table detection depends on statistics, so not statically decidable.

<a id="trie"></a>

#### String-statistics (trie) estimates narrowed \[Estimate\]

Range and `LIKE` estimates may use the string summary stored with statistics. From 170 (or with the hotfix switch) only `char`/`varchar` with a non-UTF-8 collation and `nchar`/`nvarchar` keep it; `binary`, `varbinary`, `text`, `ntext`, `image` and UTF-8-collated `char`/`varchar` fall back to the histogram. The direction of the estimate change is data dependent.

<a id="other-170"></a>

#### Other 170 changes \[Estimate\] \[Plan\]

- A hash aggregate is implementable only when all grouping keys are comparable (direct comparison).
- For `UNION` (distinct) implemented by merge, the required sort order is no longer padded with the remaining output columns.
- `WHERE rn = constant` over `ROW_NUMBER()` can be rewritten to an aggregate even when the partition column is nullable (below 170 it had to be NOT NULL).
- An index union is abandoned when one branch has fewer seek predicates than the best single index.
- Deeply nested `IIF` (more than 15 levels) is flagged before batch-mode eligibility; the consequence is not established.
- Ascending-key estimates beyond the histogram and histogram interval translation are refined; data dependent.

<a id="estimator"></a>

## Legacy versus new estimator

The two estimators differ most where the optimizer has nothing to measure: no usable statistics, a local variable whose value is not sniffed, `OPTIMIZE FOR UNKNOWN`, an opaque expression, or a fixed row source. Those are the "guess" shapes below; their numbers are functions of the table cardinality `N` and do not depend on data. Everything with a histogram is data dependent.

> A guess applies only when the column has no histogram. With `AUTO_CREATE_STATISTICS` on, a base-table column of an eligible type gets statistics at its first compilation, so the guess formulas do not apply to it. They apply to columns that cannot carry automatic statistics (columns that are not base-table columns, such as function outputs, and some types), to databases with automatic creation off, and to expressions with no statistics of their own.

<a id="ce-guesses"></a>

### Fixed guesses

| Predicate (unknown value) | Legacy | New |
| --- | --- | --- |
| `col = @v` | selectivity `N^-0.25`, i.e. `N^0.75` rows | `N^0.5` rows, at least 1 row |
| at N = 10,000 | 1,000 rows | 100 rows |
| at N = 1,000,000 | 31,623 rows | 1,000 rows |
| `col <> @v` | `1 - N^-0.25` | 0.9 for a variable; a literal (`col <> 5`) measures 0.51 (5,100 rows at 10,000 rows, 510 at 1,000, 51,000 at 100,000), where the legacy estimator gives the same `1 - N^-0.25` as for a variable (9,000, 822.172 and 94,376.6 rows) |
| `< <= > >=` | 0.3 | 0.3 |
| `BETWEEN` literals | 0.09 (0.3 × 0.3) | 0.09 |
| `BETWEEN` variables | 0.09 | `0.3 × 0.3^0.5` = 0.1643 |
| `BETWEEN` identical bounds |  | collapses to the equality guess |
| `IS NULL` | equality guess | `N^0.5` rows |
| `IS NOT NULL` | 0.9 | 0.9 |
| `col1 = col2` (same table) | 0.1 constant (100 rows at 1,000 rows, 1,000 at 10,000, 10,000 at 100,000; not `N^-0.25`) | 0.1 (the same row counts) |
| `col1 < col2`, `col1 <> col2` (same table) | 0.3 for ranges | 0.3 ranges, 0.9 not-equal |
| `f(col) = value` | 0.1 at 10,000 rows | 0.1 |
| bit column `= value` | equality guess | equality guess, not special-cased |
| bare boolean expression | 0.5 (0.33 nullable) | 0.5 (0.33 nullable) |
| `LIKE` without wildcard | 0.1 | 0.09 |
| `LIKE` with wildcards | `min(1, max(1, ln C) × max(1, W) × 0.09 / A)`; A = literal characters, W = wildcard runs, C = average column width; A = 0 gives 1.0 if W &gt; 0, else 0.09; A above the column length gives 0 | 0.09 flat |

Legacy `LIKE` examples on the formula: `'ab%'` 0.1036, `'%ab%'` 0.2072, an unknown pattern 0.0345.

<a id="ce-combine"></a>

### Combining predicates and IN lists

| Combination | Legacy | New (default) |
| --- | --- | --- |
| AND of guessed equalities on k distinct columns | `N^-(1/4 + 1/16 + 1/64 + 1/256 + 1/256 ...)`, clamped to the smallest child | exponential backoff: sort ascending, keep the four smallest, `s1 × s2^(1/2) × s3^(1/4) × s4^(1/8)` |
| AND of constant guesses (ranges, LIKE, bit) | multiplied, undamped | backoff |
| OR | `1 - ∏(1 - s_i)`, independence, no cap | `1 - backoff(1 - s_i)`, four-term cap |
| `col IN (m distinct values)`, no statistics | `1 - (1 - N^-0.25)^m`; at 10,000 rows IN-2 1,900, IN-5 4,095 rows | an OR of m equalities: `1 - backoff of m values of (1 - N^-0.5)`; at 10,000 rows IN-2 149.6, IN-5 and any longer list 186.7 rows. No list-size threshold for the new estimator. For the legacy estimator the formula holds up to 19 values (IN-6 4,685.59, IN-10 6,513.22, IN-16 8,146.98, IN-19 8,649.15 rows at 10,000 rows) and a list or OR chain of 20 or more values without statistics on the column is estimated at 1 row (with statistics on the column no such drop was seen). The estimate of the list equals the estimate of the equivalent OR in both estimators (IN-2 and `x = 1 OR x = 2` 1,900 legacy and 149.624 new; IN-5 4,095.1 legacy and 186.679 new), so the list is estimated as the OR from the first element on, not after a size threshold |

Strategy switches (new estimator): `ASSUME_MIN_SELECTIVITY_FOR_FILTER_ESTIMATES` (trace flag 9471) takes the minimum; `ASSUME_FULL_INDEPENDENCE_FOR_FILTER_ESTIMATES` (9472) multiplies; `ASSUME_PARTIAL_CORRELATION_FOR_FILTER_ESTIMATES` is the default backoff. On the legacy estimator trace flag 4137 selects minimum selectivity. Same-column OR terms are first merged into intervals.

<a id="ce-sources"></a>

### Fixed row sources

| Source | Legacy | New | Changes with level |
| --- | --- | --- | --- |
| Multi-statement TVF | 1 | 100 (1 with trace flag 9488) | Real count with interleaved execution from 140 |
| Table variable | 1 | 1 | Real count with deferred compilation from 150 |
| Temporary table created in the same batch | real count at compile time | real count at compile time | no |
| Inline TVF | expanded like a view, no fixed guess | expanded like a view, no fixed guess | no |
| `STRING_SPLIT`, `OPENJSON`, regular-expression TVFs | 50 | 50 | no |
| `TOP (@local)` | 100 | 100 | NULL count treated as unknown from 160 |

**Runtime constants.** The legacy estimator gives an expression such as `DATEADD(day, -30, GETDATE())` no value and falls back to the guesses (0.3 for a range). The new estimator evaluates it at compile time and can use the histogram. Observed on a 20,000-row table with full-scan statistics on a datetime column (dates spread over 1,000 days around today) and on an int column (0 to 999, 20 rows per value), for a predicate `col > expression`, estimated rows legacy / new (6,000 is the 0.3 guess):

| Expression | Legacy | New |
| --- | --- | --- |
| `DATEADD(day, -30, GETDATE())`, also with `SYSDATETIME()`, `GETUTCDATE()`, `DATEADD(month, -1, GETDATE())`, `EOMONTH(GETDATE())`, `DATEFROMPARTS(YEAR(GETDATE()), 1, 1)` | 6,000 (guess) | histogram (for example 10,575.8; 9,530; 16,833.3 against a true 10,600, about 9,500, about 16,800) |
| `DATEADD(day, -30, CAST(GETDATE() AS date))` | 6,000 | 10,585 (histogram) |
| `GETDATE()`, `SYSDATETIME()`, `GETUTCDATE()`, `CURRENT_TIMESTAMP`, `CAST(GETDATE() AS date)` alone | 10,000 (histogram) | 9,983.84 or 9,990 (histogram) |
| `DATEADD(day, -30, '<date literal>')` (constant arguments) | 10,752.5 (histogram) | 10,745 (histogram) |
| `ABS(-900)`, `1000 - 100`, `(SELECT 900)`, `CAST('900' AS int)`, `ISNULL(900, 0)`, `COALESCE(NULL, 900)`, `CASE WHEN 1 = 1 THEN 900 ELSE 0 END` | 2,000 (histogram) | 1,980 (histogram) |
| `DATEPART(dayofyear, GETDATE())`, `DAY(GETDATE()) + 800` | 13,130 and 3,805.71 (histogram) | 6,000 (guess) |
| `@@SPID`, `DB_ID() + 800`, `LEN(SUSER_NAME()) + 895`, `CAST(RAND() * 1000 AS int)`, `CAST(NEWID() AS varbinary(4))`, `900 + 0 * @@SPID` | 6,000 (guess) | 6,000 (guess) |
| `CHECKSUM(1) + 900` | 1,960 | 1,960 |

The new estimator does evaluate date arithmetic on `GETDATE()` and the legacy one does not, but the split is not general: the legacy estimator folds constants, bare current-date functions and date functions of literals, and it evaluates `DATEPART` and `DAY` of `GETDATE()` where the new estimator falls back to the guess. Session and non-deterministic functions (`@@SPID`, `DB_ID()`, `SUSER_NAME()`, `RAND()`, `NEWID()`) are guessed by both.

**Ascending keys.** The new estimator extrapolates for values beyond the last histogram step on an ascending key (trace flag 9489 disables this). The legacy estimator estimates 1 row there unless `ENABLE_HIST_AMENDMENT_FOR_ASC_KEYS` or trace flags 2389, 2390 or 4139 amend the histogram. Observed on a clustered key with 300,000 rows in the statistics (three full-scan statistics updates) and 20,000 later rows above the last step, statistics not updated:

| Predicate | Legacy | Legacy with `ENABLE_HIST_AMENDMENT_FOR_ASC_KEYS` (also 2389 with 2390, and 4139) | New | New with 9489 | New with the amendment hint |
| --- | --- | --- | --- | --- | --- |
| `k > 300000` | 1 | 20,000 | 6,000 | 1 | 20,000 |
| `k > 305000` | 1 | 15,000.2 | 6,000 | 1 | 15,000 |
| `k BETWEEN 301000 AND 302000` | 1 | 1,000.95 | 1,800 | 1 | 1,001 |
| `k = 310000` | 1 | 1 | 1 | 1 | 1 |

The true counts are 20,000, 15,000, 1,000 and 1. The new estimator by default does not interpolate over the 20,000 added rows: it takes the added row count as the input and applies the fixed range guesses to it (0.3 gives 6,000, 0.09 for BETWEEN gives 1,800) and gives 1 row for equality; flag 9489 turns that into 1 row. Only the amendment (hint or flags) gives estimates close to the truth in either estimator.

<a id="ce-joins"></a>

### Joins

- **Equality join without statistics** (new): selectivity `1 / min(left rows, right rows)`, so the join returns `max(left, right)` rows. For semi and anti joins and non-equality joins: the comparison guess (0.1, 0.3 or 0.9).
- **Equality join with distinct counts** (new): base containment by default, `1 / min(d1, d2)` from the join columns' distinct counts, then adjusted for redundant filters. `ASSUME_JOIN_PREDICATE_DEPENDS_ON_FILTERS` (trace flag 9476) switches to simple containment, using table cardinalities. A semi or anti join keeps the full side (selectivity 1.0 from this step).
- **Legacy**: simple containment; spatial joins without spatial statistics use the equality guess (refined at 130, see above).
- Anti-join and constant-condition changes at 130 and the semi-join changes at 130 and 140 are listed under those levels.

<a id="ce-versions"></a>

### What model versions change and do not change

- Moving between legacy and new is the big step: every guess, combination and join rule above changes.
- Within the new estimator, model versions 130 to 170 change no guess-only formula. The per-level estimate changes listed under each level come from the gated optimizer decisions, which also apply to legacy-estimator code where the code is shared, and which the hotfix switch lifts. A database at 130 with `LEGACY_CARDINALITY_ESTIMATION = ON` still takes the 130 branches inside the legacy code; a database at 120 on the new estimator takes the below-130 branches.
- Some features require the new estimator and are unavailable under the legacy one.

<a id="ce-decidable"></a>

### What is decidable

| Difference | Estimate gap decidable from code and catalog | Plan change decidable |
| --- | --- | --- |
| Equality guess `N^0.75` vs `N^0.5` | yes, a formula of the row count, once the catalog proves no statistics exist | no, plan choice depends on costs |
| AND, OR, IN combinations of guesses on distinct columns | yes | no |
| `LIKE` guess | yes for literal patterns (column width from the catalog) | no |
| MSTVF 1 vs 100 rows | yes | no in general |
| Table variable 1 row vs real count | yes | no |
| Anti-join complement, DATEDIFF boundary, histogram-based refinements | no | no |

A precise finding about the estimator can therefore state an estimate difference, never a plan change.

<a id="errors"></a>

## Changes that add or remove an error

Not silent, but they block or unblock code during a move, so they belong in a migration checklist.

| Level | Change |
| --- | --- |
| 110 | `datetime + x` where `x` is `date`, `time`, `datetime2`, `datetimeoffset`, a binary-like type or `uniqueidentifier` is accepted below 110 and an operand type error from 110. |
| 110 | Spatial values with curves (`CIRCULARSTRING` and others) and some invalid geography input raise an error below 110 and are accepted from 110; geography validity rules differ below 110. |
| 110, 120 | Additional recursive CTE restrictions; at 120 duplicate output column names in a recursive CTE resolve differently. |
| 110 | `NEXT VALUE FOR` in a statement under `SET ROWCOUNT` is checked from 110. |
| 110, 130 | Encryption with deprecated symmetric algorithms is refused (some from 110, RC2/RC4/DES/DESX/3DES variants from 130); decryption still works. From 130, `HASHBYTES` with deprecated algorithms and certificate or asymmetric-key operations with deprecated algorithms raise an error. |
| 120 | `OUTPUT ... INTO` a table with an identity column is checked for identity-insert violations from 120; silently allowed below. |
| 130 | `date` before 1753 compared with `datetime`: error below 130, result at 130. String to `bit`/`decimal` with leading blanks or a sign: error below, value at 130. `ROUND(bigint, ≤ -20)`: error below, 0 at 130. `STRING_SPLIT` becomes available. |
| 150 | Verbose truncation message 2628 instead of 8152 (message text only). |
| 160 | `GENERATE_SERIES` becomes available. |
| 170 | `REGEXP_LIKE` is accepted as a built-in only from 170; below 170 the call fails at parse time and the name is not looked up as a user function. `REGEXP_MATCHES`, `REGEXP_SPLIT_TO_TABLE` and `AI_GENERATE_CHUNKS` need 170. Observed below 170 (level 160): `WHERE REGEXP_LIKE('abc', 'a.c')` fails with error 195, Level 15, State 10, `'regexp_like' is not a recognized built-in function name.` (the name as written); `SELECT * FROM REGEXP_MATCHES(...)` and `REGEXP_SPLIT_TO_TABLE(...)` fail with error 208, `Invalid object name 'regexp_matches'.` (and `'regexp_split_to_table'`); `AI_GENERATE_CHUNKS(source = ..., ...)` fails with error 102, `Incorrect syntax near '='.`. At 170 all of them are accepted. `REGEXP_COUNT` and `REGEXP_REPLACE` are accepted at 160 and need no level. `REGEXP_LIKE` is a predicate only: at 170, using it as a scalar expression in the select list is error 156 (`Incorrect syntax near the keyword 'regexp_like'.`). |
| any | Two different `QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_n` hints; conflicting estimator hints and trace flags; `QUERYTRACEON` without sysadmin; `time` compared with another date or time type. |

<a id="strategy"></a>

## Migration strategy

The facts above split a move into three independent parts that can be staged separately: conversion results (language level, cannot be pinned per statement), optimizer behaviour (optimizer level, can be pinned per statement or lifted wholesale by the hotfix switch), and the estimator (pinned by a database scoped configuration or per statement).

### 1. Inventory what is in force today

- Database compatibility level of every database the code runs in.
- `sys.database_scoped_configurations`: `LEGACY_CARDINALITY_ESTIMATION`, `QUERY_OPTIMIZER_HOTFIXES`, `PARAMETER_SNIFFING`, and the settings that matter at the target level (`TSQL_SCALAR_UDF_INLINING`, `DEFERRED_COMPILATION_TV`, `INTERLEAVED_EXECUTION_TVF`, `BATCH_MODE_ON_ROWSTORE`, `PARAMETER_SENSITIVE_PLAN_OPTIMIZATION`, `OPTIONAL_PARAMETER_OPTIMIZATION`), including their `FOR SECONDARY` values.
- Global trace flags (`DBCC TRACESTATUS(-1)`): 4199, 9481, 2312, 2371, 4136, 11042 and any others in the startup parameters.
- Plan guides (`sys.plan_guides`) and Query Store hints (`sys.query_store_query_hints`): both replace the hints written in the code.
- Statement hints in the code: `QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_n`, `FORCE_LEGACY_CARDINALITY_ESTIMATION`, `ENABLE_QUERY_OPTIMIZER_HOTFIXES`, `QUERYTRACEON`.

### 2. Fix silent result changes before raising the level

These change results the moment the database level changes, and no hint pins them back. Find and fix them first:

- Mixed `datetime` / `datetime2` or `datetimeoffset` comparisons (scale 3 or more), including parameters and variables declared with the other type, `IN`, `BETWEEN` and joins.
- Conversions from `datetime` to `datetime2`, `time` or `datetimeoffset` with scale 4 to 7, explicit or on write.
- `DATEPART` and `DATEDIFF` in milliseconds, microseconds or nanoseconds on `datetime`.
- `CONVERT` or `TRY_CONVERT` with a style that can be NULL.
- `smallmoney * smallmoney`; `float`/`real` to `decimal` with large scales; `datetime` to integer types.
- Persisted computed columns, indexed views, filtered indexes and CHECK constraints over any of the above. Run DBCC CHECKDB with global trace flag 139 before the move to find stored values that the new rules would compute differently, and plan to rebuild them after.
- For databases at 100 or 110: `SOUNDEX`, `xml.exist() = 0` on nullable xml, double-byte `SUBSTRING`, OPENXML alias decimals, date-to-text with month names under non-English sessions, `MERGE $action` under a separate catalog collation, and deployment scripts that alter disabled triggers.

> A `QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_n` hint, a plan guide or a Query Store hint pins plans, not results. After the database level changes, a statement hinted back to 120 still computes datetime, conversion and style results with the new database level's rules.

### 3. Separate the estimator from the level

A common, safe sequence: raise the database level with `LEGACY_CARDINALITY_ESTIMATION = ON`, so that result changes and the direct-comparison features are taken first while estimates stay on the model the workload was tuned for; then capture a Query Store baseline and turn the new estimator on. Remember what that leaves in place: the gated per-level refinements still switch on with the level even under the legacy estimator, and `FORCE_DEFAULT_CARDINALITY_ESTIMATION` is a no-op for statements whose optimizer level is below 120.

### 4. What improves by itself

- 130: parallel `INSERT ... SELECT` with `TABLOCK`; batch-mode sort and window aggregates; sublinear statistics update threshold on large tables; parallel sampled statistics.
- 140: interleaved execution for MSTVFs; narrow DML plans with nonclustered columnstore indexes; batch-mode memory grant feedback; direct SRID check in spatial filters.
- 150: table-variable deferred compilation; scalar UDF inlining; batch mode on rowstore; row-mode memory grant feedback; parallel plans with `SESSION_CONTEXT`.
- 160: PSP; variable filters pushed below window functions; index union up to 100 OR arms; DOP and CE feedback.
- 170: optional parameter optimization; PSP and OPPO for DML.

Each of these is blocked by anything that keeps the statement's optimizer level below its threshold: the database level, a module's recorded level, a `QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_n` hint inline, in a plan guide or in a Query Store hint. The hotfix switch does not deliver any of the direct ones; it only delivers the gated refinements.

### 5. What can regress, and how to pin it

- Estimates: the legacy-to-new step and the gated refinements. Detect with Query Store regression reports after the move. Pin a regressed statement with a Query Store hint: `USE HINT('FORCE_LEGACY_CARDINALITY_ESTIMATION')` for estimator regressions, `QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_n` for plan-shape regressions. Remember that the level hint also turns off every direct feature above `n` for that statement and, below 120, also selects the legacy estimator.
- PSP or OPPO dispatchers that do not help: `DISABLE_PARAMETER_SENSITIVE_PLAN`, `DISABLE_OPTIONAL_PARAMETER_OPTIMIZATION`, or the database scoped configurations.
- Scalar UDF inlining or table-variable deferred compilation that hurts: these hints are not accepted as Query Store hints; use the database scoped configuration, `WITH INLINE = OFF` on the function, or a code change.
- Trace flag 4199 or `QUERY_OPTIMIZER_HOTFIXES` on an old level gives the newer gated optimizer fixes without moving the level, but none of the direct features and none of the result changes. It cannot turn a gated change off at or above its level.

### 6. What a static scan can decide

From code plus catalog: every silent result change in this page (operand types, styles, collations, nullability, level), the eligibility of every direct feature (level, hints, database scoped configurations, object kinds), PSP and OPPO exits, and estimate differences for guess-only shapes. Not decidable: whether a plan changes, histogram-based estimate changes, and anything replaced by a plan guide or Query Store hint the scan cannot see.

Part of [SilentScan](index.md), a static analyser for SQL Server code.

[Rule catalog](rules.md) · [Source](https://github.com/bhattumang7/mssql-silentscan)
