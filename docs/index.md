---
title: "SilentScan — detect the bugs SQL Server never warns you about"
description: "A free static analyzer for SQL Server / T-SQL. Rules read from your code and schema — no execution plan needed. Finds slower plans, wrong results and lost data before they reach production."
image: /logo-512.png
---

<a id="top"></a>

![MsSQL SilentScan](logo.svg)

[Rules](rules.md) · [Compat levels](compatibility-migration.md) · [How it works](#loop) · [Get started](#usage) · [GitHub](https://github.com/bhattumang7/mssql-silentscan)

**Free to use** / SQL Server &amp; T-SQL / static analysis

# Detect the bugs SQL Server never warns you about.

SilentScan is a static analyzer for SQL Server that reads your T-SQL and your database's real catalog, tracing every column through views and functions to its base table. It finds code that compiles, runs and returns the right rows on test data, **yet is slower, wrong or quietly losing data**.

- Slower plan
- Wrong result
- Lost data

[Get it on GitHub →](https://github.com/bhattumang7/mssql-silentscan) [Browse the rule catalog](rules.md) No execution plan needed

## Example: Silent slowdown

`dbo.Orders.OrderCode varchar(20) SQL_Latin1_General_CP1_CI_AS` · `@code nvarchar(20)`

```sql
SELECT * FROM dbo.Orders WHERE OrderCode = @code
```

| Who | Verdict |
| --- | --- |
| SQL Server | no error · no warning · no log entry |
| SilentScan | **column converted, not the value** · index seek lost · read from the types and the collation |

`nvarchar` outranks `varchar`, so the column is the side that gets converted, and under a SQL collation that turns the seek into a scan — same rows, more reads, every time it runs. Declare `@code` as `varchar(20)` and the seek comes back. The declared types and the column's collation decide it, so SilentScan says it without running the query; the execution plan is where the rule was *proven*, not where the finding comes from.

| | |
| --- | --- |
| 308 | rules, one schema |
| Read-only | SELECTs, no DDL or DML |
| SARIF | plus JSON, HTML, text |
| Local | runs on a dev copy |

<a id="loop"></a>

The loop

## Caught on your machine, not in production.

Every rule is provable from the code and the schema, which is what lets the scan run before the commit instead of after the incident. That matters most for SQL nobody read closely — the kind an assistant drafts in seconds and a reviewer skims because it looks fine.

1. **Write.** You or your AI assistant drafts the SQL. It compiles and it passes the smoke test — that was never the hard part.
2. **Scan.** Run `scan-db` against a disposable dev copy. It reads the catalog and your module text — no plan, no workload, nothing executed.
3. **Fix.** Findings come back as JSON or SARIF with rule id, location, base column and the evidence behind the verdict. Fix, re-scan, watch it disappear.

<a id="coverage"></a>

Coverage

## 308 rules in ten families. One finding schema.

Some rules are oracle-backed and carry a verdict about what the plan will do. Some are pure catalog facts. Some are syntax-only and cheap. All of them read the same code and schema, report the same way, filter the same way, and gate CI the same way.

- [Conversions &amp; silent write loss](rules.md#conversions)<br>Which side of a comparison gets converted and whether the seek survives, plus assignments and built-ins that truncate, round, or drop a fraction or an offset with no error.
- [Sargability &amp; index shape](rules.md#sargability)<br>Function-wrapped columns, leading-wildcard `LIKE`, column arithmetic, composite-index predicates that leave the leading key open, and seeks that turn into key lookups.
- [Silently wrong results](rules.md#wrong-results)<br>`NOT IN` over a nullable subquery, a subquery column that binds to the outer query, `= NULL`, an outer join collapsed by its own predicate, `RAND()` drawn once per query.
- [Predicates &amp; parameters](rules.md#predicates)<br>Catch-all parameters, local variables and reassigned parameters the estimate can't see, float equality, under-length parameters, and filtered indexes a parameter can never use.
- [Plan shape &amp; parallelism](rules.md#plan-shape)<br>Scalar UDFs that block inlining, table-valued functions used as row-count fences, forced-serial constructs, literals forced parameterization can't replace, CTEs re-run per reference.
- [Control flow &amp; transactions](rules.md#control-flow)<br>A `TRUNCATE` whose failure a `CATCH` swallows, an `OUTPUT` parameter left unassigned on some path, `@@ROWCOUNT` read after it was reset, implicit transactions left open.
- [Dynamic SQL](rules.md#dynamic-sql)<br>Text that can be *proven* constant is analyzed exactly like static SQL, remapped to its real source line. Anything unprovable is counted and reported, never quietly treated as clean.
- [Catalog, indexes &amp; settings](rules.md#catalog)<br>Untrusted foreign keys and `CHECK` constraints, duplicate and subsumed indexes, unindexed foreign keys, and database or `SET` options that change results or plans.
- [Query anti-patterns](rules.md#query-patterns)<br>Row-by-row DML in a loop, `MERGE` without `HOLDLOCK`, `DISTINCT` masking a join fan-out, `TOP` without `ORDER BY`, table variables estimated at one row.
- [Triggers &amp; cross-module calls](rules.md#cross-module)<br>Triggers that collapse a multi-row `inserted` set into one value, and arguments that lose data crossing a procedure, function or `sp_executesql` boundary.
- [All rules →](rules.md)<br>Every rule gets its own page: what it finds, why it matters, and how to fix it.

<a id="precision"></a>

Precision

## A finding you can trust is worth ten you have to check.

Precision beats recall everywhere in this tool. One false positive costs more attention than ten missed true positives, so a rule that can't prove its claim says so instead of guessing.

### Proven in the lab, not at scan time

Your scan never asks the server for a plan. But before a verdict-bearing rule ships, it has to earn its claim: it defines a specific plan-XML marker and is checked against a live SQL Server instance rather than a published compatibility matrix. A conversion rule ships only once the plan shows `CONVERT_IMPLICIT` on the column side — never inferred from whether a small table happened to scan anyway.

Rules state their engine-version sensitivity too: 2017 interleaved execution, 2019 UDF inlining, 2022 cardinality-estimator behavior. Rules that state a purely structural fact need no oracle and claim none. What you get back is what your code makes possible for the engine — a static verdict, never a guess about your workload.

### Lineage all the way down

Most analyzers stop at whichever layer they parse first. A dynamic-SQL string proven constant at compile time is reparsed and handed back to the *same* lineage resolver static SQL uses — so a predicate buried inside `EXEC(@sql)`, against a view built on another view, still traces to the real base column — all of it from the text and the catalog, with nothing executed.

app code `EXEC(@sql)` → reparsed `view L2` → resolved `view L1` → resolved `dbo.T.Col`

*Depth 2 · resolved without running a thing.*

<a id="ai"></a>

Built for the AI development loop

## Written for a machine to read, and to stay put.

Nothing about SilentScan is AI-specific, and that is exactly what makes it usable by an assistant: it is a command-line tool whose entire output is machine-readable, running where the code is being written.

- **Machine-readable by default.** Versioned JSON or SARIF, deterministically ordered, every finding carrying its rule id, location, resolved base column, indexed flag, confidence tier and the evidence behind the verdict. Enough for an assistant to fix the SQL and re-run the scan to prove the finding is gone.
- **It stays on your machine.** The scan is read-only — `SELECT`s only, no DDL, no DML — the analysis core makes no network calls, and nothing is uploaded to a service or a model provider. Your schema, your module text, your findings.
- **It says what it doesn't know.** Uncertain inference reports `Unknown`. Dynamic SQL that can't be proven constant is counted with a machine-readable reason. An assistant acting on a confident wrong answer is worse than one told plainly what isn't known.
- **Or just gate CI.** The same run emits SARIF, with each rule's `helpUri` pointing at its own page in the catalog — so the explanation travels with the finding.

<a id="usage"></a>

Usage

## One command, one pass, every rule.

SilentScan connects to a live database, reads its catalog from engine metadata instead of guessing from parsed DDL, and runs every readable view, procedure, function and trigger through every rule in a single pass.

<a id="get-started"></a>

### Get started

- The .NET 10 SDK and git.
- A dev copy of your database, and a login that can read its catalog and module definitions (`VIEW DEFINITION`).

```bash
git clone https://github.com/bhattumang7/mssql-silentscan.git
cd mssql-silentscan
CONN="Server=localhost;Database=AppDev;User ID=reader;Password=<password>;TrustServerCertificate=True"
dotnet run --project src/SilentScan.Cli -- scan-db "$CONN"
```

The default is a readable text report. Pick another with `--format` and write it to a file with `--output`:

```bash
# one self-contained offline page with search, filters and sorting
dotnet run --project src/SilentScan.Cli -- scan-db "$CONN" --format html --output scan.html
# the versioned findings schema, for a tool or an assistant
dotnet run --project src/SilentScan.Cli -- scan-db "$CONN" --format json --output scan.json
# for CI; each rule's helpUri links to its page in the catalog
dotnet run --project src/SilentScan.Cli -- scan-db "$CONN" --format sarif --output scan.sarif
# the text report as a shareable Markdown document
dotnet run --project src/SilentScan.Cli -- scan-db "$CONN" --format markdown --output scan.md
```

<a id="finding-json"></a>

### What a finding looks like

The example at the top of this page, as one finding in `--format json`. Type objects are trimmed (`…`) for length.

```json
{
  "Verdict": "ScanForced",
  "Column": {
    "TableQualifiedName": "dbo.Orders",
    "ColumnName": "OrderCode",
    "Type": { "Category": "VarChar", "Length": 20, "Collation": { "Name": "SQL_Latin1_General_CP1_CI_AS", … }, … },
    "Indexed": true,
    "Depth": 0,
    "Provenance": { "$type": "BaseColumn", … },
    "IndexName": "IX_Orders_OrderCode"
  },
  "OtherOperand": {
    "$type": "Value",
    "Type": { "Category": "NVarChar", "Length": 20, … },
    "VariableName": "@code",
    "IsFormalParameter": true
  },
  "Operator": "=",
  "PredicateFragmentText": "OrderCode = @code",
  "Confidence": "High",
  "RuleId": "silentscan/verdict/scan-forced",
  "Location": { "SourcePath": "dbo.usp_FindOrder", "Line": 7, "Column": 11 }
}
```

## Free, and it never leaves your laptop.

Clone it, point it at a dev copy, read the findings.

[Get it on GitHub →](https://github.com/bhattumang7/mssql-silentscan) [See what it finds](rules.md)

Parsing via `Microsoft.SqlServer.TransactSql.ScriptDom` — SQL Server / T-SQL only.

[Source](https://github.com/bhattumang7/mssql-silentscan) · [Rule catalog](rules.md) · [Compatibility levels](compatibility-migration.md)
