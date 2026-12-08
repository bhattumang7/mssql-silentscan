# Detection reference

Facts about SQL Server's own behaviour that can't be re-derived from our code,
and decisions that would otherwise be re-proposed. Not a plan — see
`detection-tasklist.md` for open work. Every fact below is engine behaviour,
confirmed independently of any one tool's output.

## Type comparability and implicit conversion

- **General comparability (can two types be compared at all, independent of
  category).** The engine excludes exactly `text`, `ntext`, `image`,
  `xml`, and CLR user-defined types from general comparability; every other
  base type - including `sql_variant` - is comparable. This is precisely
  `VerdictClassifier.IsOutOfModelCategory`'s exclusion list, minus
  `SqlVariant`: `sql_variant` is comparable in general (its actual
  comparison semantics depend on the boxed runtime value, which is why it
  still can't carry a static verdict), matching the deliberate carve-out in
  `VerdictClassifier.ClassifyWithReason` that lets `sql_variant` flow through
  the normal precedence rule instead of a blanket Unknown.

- **Dominant-type selection for CASE/COALESCE/IIF and set operations.** When
  two operand types differ, the higher-precedence side wins outright *except*
  for three pairs that are the "same underlying storage family, fixed vs.
  variable length" - `char`/`varchar`, `nchar`/`nvarchar`,
  `binary`/`varbinary`. For those three pairs specifically, the
  variable-length member always wins over the fixed-length one, independent
  of operand order. This is exactly `SqlTypeCategory`'s ordinal order
  (`VarChar` > `Char`, `NVarChar` > `NChar`, `VarBinary` > `Binary`) and
  exactly what `ExpressionTypeInferencer.Combine` already implements.

- **The fixed/variable-length promotion isn't limited to the three
  same-family pairs above - it also applies across families, and this half
  was missing.** Oracle-confirmed (Docker SQL Server 2025, real columns and
  a non-foldable `CASE` condition so the constant-folding behavior above
  doesn't mask the merge): `varbinary` vs. `char` merges to `varchar`, not
  `char`; `varbinary` vs. `nchar` merges to `nvarchar`, not `nchar`; `varchar`
  vs. `nchar` merges to `nvarchar`, not `nchar` - in every case, whichever
  side wins by precedence gets promoted to its variable-length counterpart
  whenever the *other*, losing side is itself variable-length, even though
  the two sides aren't the same char/binary family. `binary` vs. `char`
  (both fixed) correctly stays `char` - no promotion when neither side is
  variable. `ExpressionTypeInferencer.Combine` previously picked the
  higher-precedence operand's category verbatim with no cross-family
  promotion check, so it under-shot to the fixed-length category for these
  three pairs specifically - the length itself was already correctly left
  unknown (`LengthKnown: false`) for any cross-category string merge, so
  this was a category-only gap, not a length one. Fixed by promoting the
  winning category to its variable-length counterpart whenever the losing
  side is one of `VarBinary`/`VarChar`/`NVarChar`.

- **Collation coercibility for CASE/dominant-type merging has exactly three
  tiers, and a column's own DDL-level `COLLATE` clause carries the *same*
  tier as a column that merely inherits the database's default collation -
  there is no fourth, stronger tier for a column with its own explicit
  per-column `COLLATE`.** Oracle-confirmed directly (Docker SQL Server 2025):
  a `CASE` merging one column with its own `COLLATE Latin1_General_CS_AS` and
  one plain column that inherits a differently-named database-default
  collation raises Msg 457 ("collation of the value is unresolved due to a
  collation conflict") exactly like two differently-collated
  DDL-`COLLATE`'d columns do - the database-default column's collation is
  never silently overridden by the other side's. The three real tiers,
  weakest to strongest: no collation/coercible-default (a literal or
  expression result with no name of its own - modeled as a `null` `Collation`
  rather than a numbered rank, since it always defers to whichever operand
  does carry one), "implicit" (any column's own effective collation,
  regardless of whether that name came from the column's own DDL `COLLATE`
  clause or the database default - a single tier), and an explicit `COLLATE`
  clause on the expression itself (strongest - always wins outright, and two
  different explicit `COLLATE` clauses in direct conflict raise Msg 468
  unconditionally, no tie-break). `Collation.CoercibilityRank` previously
  modeled the column-DDL-explicit and database-default sources as two
  different ranks (implicitly claiming a DDL `COLLATE` on a column outranks
  the database default) - `ExpressionTypeInferencer`'s CASE merge is the only
  consumer of this rank, and the wrong two-rank model meant a genuine
  Msg-457-shaped conflict between such a pair would have been silently
  resolved to the DDL-explicit column's collation instead of correctly
  flagged as ambiguous. Fixed by collapsing both sources to the same rank.

- **A compile-time-constant CASE/IIF condition (e.g. `WHEN 1=1`) is folded
  before dominant-type selection runs**, so the untaken branch's type never
  enters the merge - the result is just the taken branch's own declared
  type. This looks like a different, "position wins" merge rule if a probe
  uses a constant condition; it is not a distinct type rule, it is dead-code
  elimination happening first. A genuinely non-constant condition (a real
  column predicate) always goes through the ordinary dominant-type merge
  above, regardless of whether the operands are columns or variables.

- **Sargability of a predicate that requires CONVERT_IMPLICIT splits into two
  independent mechanisms**, matching `VerdictClassifier`'s own split:
  - Cross-category conversion (e.g. `varchar` column vs. an `int` value)
    goes through the engine's "dynamic range through convert" path -
    `RangeSeek` when available, never for a same-category length/MAX
    mismatch.
  - Same-category, MAX-vs-bounded-length mismatch (e.g. `varchar(20)`
    column vs. a `varchar(MAX)` value) goes through a *different*,
    dedicated "range with mismatched types" path - also capable of
    `RangeSeek`, selected independently of the cross-category path above.
  Both paths are real, independent constructs in the optimizer, not one
  mechanism with two callers - which is why `VerdictClassifier`'s remarks
  are correct to describe them as genuinely different branches rather than
  variations of the same rule.

- **A DECIMAL/NUMERIC column of scale 0 compared with a FLOAT value (column
  precision 15 or less) or a REAL value (column precision 7 or less) is not
  converted in a plan that seeks.** The engine treats the conversion to the
  approximate type as exact, so such a plan shows no conversion on the column (a direct seek for `=`;
  ranges, `BETWEEN` and `IN` lists seek through a dynamic range with no
  residual conversion, as INT against FLOAT does). This holds on SQL Server 2022 and 2025 for `=`, ranges, `BETWEEN`, `IN` lists and
  subqueries, joins to a FLOAT or REAL column in either operand order, variables,
  parameters and literals, and any index key position or direction. `FLOAT(n)`
  with n up to 24 is REAL. DECIMAL(16,0) and above, any scale above 0, BIGINT,
  MONEY and SMALLMONEY against either type still convert the column (a range
  seek with the conversion as a residual). Only the comparisons that leave the
  column alone are covered: `=`, `<`, `>`, `<=`, `>=`, `<>`/`!=`, `!<`, `!>`,
  `BETWEEN`, `NOT BETWEEN` and `IN` lists or subqueries (checked with `D15` and
  `D16` columns on both servers). "Not converted" describes a plan that seeks,
  including one forced to seek for a non-covering query; when the optimizer
  chooses a scan (a small table, or a lookup it costs as dearer) the residual
  predicate evaluates the same conversion, which loses no seek. `NOT IN`, a negated `IN` list, `<> ALL`,
  `> ANY` and `IS DISTINCT FROM` keep a conversion of the column in a residual
  predicate or a scan even at precision 15, and `LIKE` converts both sides to
  strings and scans whatever the precision, so none of those is covered by
  this exception.

- **A real-data probe's plan CHOICE for the dynamic-range-through-convert path
  is a cardinality-driven fact, not a structural one, and must not be
  confused with the other.** A same-table WHERE-clause column-vs-column
  comparison, probed with 5,000 real rows and real statistics, shows the
  optimizer choosing a plain scan over the dynamic range seek a JOIN
  predicate on the identical type pair keeps. That looks like a structural
  "needs an outer row source" rule, but it isn't one: this project's own
  DDL-only oracle harness (no data at all) shows `GetRangeThroughConvert`
  compiled into the plan for the same-table shape too - the construct is
  structurally available either way, and real data merely changes whether
  the optimizer's cost model prefers it, exactly the cardinality-dependence
  CLAUDE.md's own rule excludes from a static verdict. Column-vs-column -
  same table or joined - correctly keeps the matrix's plain
  column-vs-variable-probed answer; do not special-case it again from a
  real-data probe without re-confirming against the DDL-only harness first.

- **A narrow (non-unicode) column longer than 4000 characters compared
  against a unicode MAX value/column loses the seek entirely
  (`Clustered Index Scan`), even under a Windows collation where the same
  category pair at a bounded length gets a genuine dynamic-range seek** -
  a length-triggered promotion, not just the plain cross-category case
  the conversion model covers. Single-probe oracle-confirmed (5,000-row
  real data, Windows collation, `varchar(4001)` vs `nvarchar(MAX)`); the
  control at a bounded length (`varchar(10)`) seeks cleanly, so the
  divergence is attributable to the length threshold and not row count or
  statistics. The conversion model encodes this: a
  non-Unicode column longer than 4000 characters converts to a MAX Unicode
  type, which cannot be seeked through. Not yet swept across collation families
  or the reverse operand order - only the single probed shape is confirmed.

- **The `json` type (native, SQL Server 2025+, not the `NVARCHAR`-backed
  legacy pattern) is stricter than `xml`: it is not comparable at all, not
  even against a bare `NULL` literal.** Oracle-confirmed directly (SQL Server
  2025, `RTM-CU8`): `json = json`, `json = '{}'`, and `json = NULL` (as
  opposed to `IS NULL`) all raise Msg 13636, "The JSON data type cannot be
  compared or sorted, except when using the IS NULL operator." `IS NULL`/
  `IS NOT NULL` work normally. Routed through `SqlTypeCategory.Json` and
  `VerdictClassifier.IsOutOfModelCategory`, same as `xml`.

- **`xml` and legacy large-object (`text`/`ntext`/`image`) columns raise
  distinct, shape-dependent compile errors outside `IS NULL`/`IS NOT NULL` -
  never a single blanket message.** Oracle-confirmed directly (Docker,
  compat 160): a comparison operator (`=`/`<>`/`<`/`>`/`<=`/`>=`), `IN`,
  `BETWEEN`, or `NULLIF` against two `xml` columns raises Msg 305 ("The XML
  data type cannot be compared or sorted, except when using the IS NULL
  operator"); the identical shapes against `text`/`ntext`/`image` raise Msg
  402 ("The data types ... are incompatible in the ... operator") instead -
  `xml`'s own Msg 305 only appears for `text`/`ntext`/`image` in `ORDER
  BY`/`GROUP BY` (there it is Msg 306, wording nearly identical to Msg 305
  but naming `LIKE` as a second exception `xml` doesn't get). `xml` compared
  against a differently-typed, resolved operand (a string literal) raises
  Msg 402 too, not Msg 305 - the blanket message is reserved for same-
  category-shaped comparisons. `SELECT DISTINCT` over either family raises a
  third message, Msg 421 ("... cannot be selected as DISTINCT because it is
  not comparable"). `LIKE` against `text`/`ntext` compiles and runs
  normally (the engine's own Msg 306 text names it as the second exception);
  there is no equivalent exception for `xml`.

- **A `CASE`/`COALESCE` branch over an `xml`/legacy-large-object column never
  raises a comparability error - only `NULLIF` does.** Oracle-confirmed:
  `CASE WHEN ... THEN XmlCol ELSE XmlCol2 END` and `COALESCE(XmlCol,
  XmlCol2)` both compile and run, because neither construct compares its
  branches against each other (it picks one). `NULLIF(XmlCol, XmlCol2)`
  does compare its two arguments internally and fails with the same Msg
  305/402 the other comparison shapes get. A rule flagging "operand not
  comparable" in a `CASE`/`COALESCE` branch would be a false positive; do
  not re-propose it.

- **`ALTER TABLE ... ALTER COLUMN` between a char-family type
  (`char`/`varchar`/`nchar`/`nvarchar`) and `binary`/`varbinary` only fails
  in one direction, and length/collation differences on their own never
  fail.** Oracle-confirmed (standing Docker instance): retyping a char-
  family column directly to `binary`/`varbinary` raises Msg 257 ("Implicit
  conversion from data type ... is not allowed. Use the CONVERT function to
  run this query.") - there is no implicit conversion that way, and
  `ALTER COLUMN`'s own syntax has no way to carry an explicit
  `CONVERT`/`CAST` alongside the new type. The reverse direction
  (`binary`/`varbinary` retyped to a char-family type) always deploys - the
  implicit conversion exists that way. Independently, an `ALTER COLUMN`
  that changes only length, or only collation (same string family, e.g.
  `Latin1_General_CI_AS` to `Latin1_General_CS_AS`), always deploys too;
  neither is a real risk on its own. Not modeled: the failing direction is a
  hard, loud DDL-time error (out of scope), and no rule exists for it.

- **`ALTER TABLE ... ALTER COLUMN` narrowing a `DECIMAL`/`NUMERIC` column's
  declared precision or scale below its current catalog value is a DDL-time
  risk decided by the actual stored data, not just the declared range.**
  Oracle-confirmed: if any existing row's whole-number part no longer fits
  the narrower precision, the `ALTER COLUMN` statement itself fails with Msg
  8115 ("Arithmetic overflow error converting numeric to data type
  numeric"). If every value fits, the statement succeeds silently and any
  digits past the new scale are rounded away with no warning. A
  `TIME`/`DATETIME2`/`DATETIMEOFFSET` column's fractional-seconds scale
  narrowing only ever takes the silent-rounding path - truncating digits
  past a time value's seconds can't overflow. Not modeled: detecting this
  requires comparing a column's declared type before and after an
  `ALTER COLUMN`, but a live catalog read (`scan-db`'s only entry point)
  retains no history of a table's past DDL - `sys.columns` only ever shows
  the current type. The prior type is recoverable only when the `ALTER
  COLUMN` statement's own text happens to survive as part of a persisted
  routine body (an unusual deployment shape), not for the normal case of a
  top-level deployment script, so a rule keyed on this comparison is
  unreachable via the tool's real entry point and was removed rather than
  kept silent.

- **The full `binary`/`varbinary`/`char`/`varchar`/`nchar`/`nvarchar`
  precedence order is a single total order with no ties**, confirmed
  directly against a live instance (self-contained `UNION ALL` probes
  comparing every pair both ways): `binary < varbinary < char < varchar <
  nchar < nvarchar`, matching `SqlTypeCategory`'s own enum declaration
  order exactly. There is no divergence from the published precedence
  table for this group.

- **`json`, `hierarchyid`, `geometry`, `geography`, and `vector` have no
  implicit-conversion path to `xml`, `sql_variant`, a user-defined CLR
  type, or to each other.** Oracle-confirmed directly: every cross-type
  comparison among these categories fails to compile ("Operand type clash",
  "The data types ... are incompatible in the ... operator", or "Invalid
  operator for data type"), regardless of which side is which. Their
  relative position in a general type-precedence table is therefore
  real but behaviorally inert for any implicit-conversion decision - no
  input can ever exercise it, so there is nothing for a sargability or
  type-inference rule to get wrong here.

- **A `CASE`/`UNION`-style branch merge that lands two character-family
  branches in the same collation-coercibility tier with different actual
  collation names is the real "cannot resolve the collation conflict"
  trigger - not merely "the two branches have different collations."**
  An explicit `COLLATE` clause on one branch sits in a strictly higher
  coercibility tier than an ordinary column's collation, which in turn
  outranks a database-default collation; the higher tier always wins
  outright and silently, with no error, regardless of which branch it
  appears in. Only a genuine tie (same tier, different collation name) is
  ambiguous. A rule that treats every same-category, differently-collated
  branch pair as unresolvable will false-positive on the common case of one
  branch carrying an explicit `COLLATE` clause.

- **A legacy large-object type (`text`/`ntext`/`image`) is not a legal
  conversion target when its own collation is UTF-8 or supplementary
  -character-aware** (collation names ending `_UTF8` or `_SC`/`_SC_UTF8`
  respectively) - **the same collations are perfectly legal on a modern
  `varchar(max)`/`nvarchar(max)` target.** This is a property of the legacy
  LOB type family specifically, not of UTF-8/supplementary-character
  collations in general.

- **An explicit `COLLATE` clause always outranks the collation of whatever
  it's applied to, regardless of which kind of expression carries it** -
  not just literals. `COLLATE` can be written directly after a column
  reference, a function call, a parenthesized expression, a variable, or a
  literal, and in every case it wins over that expression's own inherited
  collation, the same coercibility ordering that governs `CASE`/`UNION`
  branch merges above.

- **`SUM`/`AVG` of a `decimal`/`numeric` argument always widen the result's
  precision to 38, regardless of the input precision** - oracle-confirmed
  directly, this is not the "input precision + 10, capped at 38" formula
  documented for some other contexts. `SUM` keeps the input's own scale;
  `AVG` widens scale to `max(input scale, 6)` on top of the precision jump
  (the same scale floor plain decimal division uses). `MIN`/`MAX` of the
  same argument do not widen precision or scale at all.

## Sargability and index eligibility

- **A column-side implicit conversion in a comparison surfaces as a
  `<PlanAffectingConvert>` element inside the plan's own `<Warnings>` (a
  direct child of `<QueryPlan>`, not of the individual `<RelOp>` the
  conversion lives under) - a second, independent showplan signal alongside
  the `<Convert Implicit="1">` AST node wrapping the column, but the two do
  not always agree.** A cross-type-family conversion (e.g. `char` compared
  against an `int`) always raises a `Cardinality Estimate`-flavoured warning
  regardless of row count, indexing, or heap-vs-clustered storage - confirmed
  at row counts from zero to several thousand. A same-family, *same-collation*
  string widening (`varchar` compared against `nvarchar`, matching collation,
  no numeric family crossing) produces no `<Warnings>` element at all even
  though the AST still carries the same `<Convert Implicit="1">` node. **A
  genuine collation *conflict* between two same-category string operands
  (two different, incompatible collation names forcing the engine to convert
  both sides) is a distinct trigger from either of the above: it raises a
  `Seek Plan`-flavoured warning immediately, confirmed even against a
  near-empty table - it is not gated by the 500-row threshold at all.** A
  separate, `Seek Plan`-flavoured warning additionally appears for the
  cross-type-family case once the table's cardinality estimate crosses a
  fixed threshold of 500 rows (confirmed to flip exactly between 499 and 500
  rows with fresh full-scan statistics) - so the 500-row gate is specific to
  the cross-family scenario; a same-category collation conflict is
  ungated. Because the warning is plan-level rather than
  operator-scoped and its `Expression` text renders the column reference
  using whatever qualification the query itself used (a bare alias if the
  query aliased the table), the element's presence is a reliable
  corroborating signal but its text cannot be reliably parsed back to a
  specific column when a plan has more than one candidate conversion.

- **The engine's comparison-operator sargability gate treats every non-bare-column operand
  identically - there is no per-wrapper-type unwrapping.** A column wrapped in a function call,
  CAST/CONVERT, or arithmetic is rejected from range-seek eligibility by the same single check
  that requires an operand to be a bare column reference; none of these wrapper shapes gets any
  special-cased handling that would let it through. This confirms there is no case where the
  engine quietly rescues a function-wrapped/CAST/arithmetic-wrapped predicate into a seek *as
  that same predicate* - the loss of the wrapped comparison's own seek eligibility is
  unconditional. **This does not mean the query never seeks, for CAST/CONVERT specifically -
  see the correction below.**

- **Correction to the claim above: a CAST/CONVERT of an indexed column to another type in the
  same numeric family or the same non-offset datetime family still produces an Index Seek in the
  final plan, across essentially every category pair within that family (including
  precision/scale-narrowing decimal casts and datetime2-to-date truncation) - the optimizer
  pushes the conversion onto the constant side of the comparison (`GetRangeThroughConvert` in
  the plan XML) and seeks a synthesized range, keeping the original wrapped comparison only as a
  residual filter.** Oracle-confirmed (`SHOWPLAN_XML`, `PhysicalOp`) across int/bigint/decimal/
  float/money and date/time/smalldatetime/datetime/datetime2 combinations in both narrowing and
  widening directions. Two exceptions found: a `datetimeoffset` column cast *away* to
  `datetime2`/`date` never seeks (the reverse direction - a non-offset column cast up to
  `datetimeoffset` - does); and any conversion crossing into or out of the string family (numeric
  or datetime column cast to a string type, or the reverse, or even a same-collation
  same-semantics string-to-string widening) never seeks - only numeric-family and
  non-offset-datetime-family conversions get this treatment. `CastOrConvertOnColumn`'s
  suppression previously matched only same-category conversions (via `SqlType.NeedsConversionFrom`,
  category equality plus a string-collation check), so any category-changing numeric or datetime
  cast was flagged as blocking the seek when the real engine still seeks through it - a false
  positive; fixed to also suppress whenever source and target are both numeric-family or both
  datetime-family with the column side not `datetimeoffset`.

- **An explicit `CAST`/`CONVERT` of a column keeps a real `Convert` node in the plan - and loses
  the seek - even when the source and target types are 100% identical, for string and binary
  types specifically; numeric and date/time types are elided as true no-ops instead.**
  Oracle-confirmed (`SHOWPLAN_XML`): `CAST(IntCol AS INT)`/`CONVERT(DECIMAL(10,2), DecimalCol)`
  compile away entirely (no `Convert` node, still an Index Seek) when the target type matches the
  source exactly, but `CAST(VarcharCol AS VARCHAR(<same length>))` and
  `CONVERT(VARBINARY(<same length>), BinaryCol)` keep an explicit, `Implicit="0"` `Convert` node
  and force a scan regardless. `CastOrConvertOnColumn`'s no-op-conversion suppression previously
  matched on type category alone (ignoring this string/binary exception), producing a false
  negative for an identical-type string or binary cast; fixed to never suppress for a
  string-family or binary-family source type.

- **`LIKE` sargability is decided by a dedicated range-transform step, separate from the general
  comparison-operator gate above.** For a *literal* pattern, it inspects the text for a
  disqualifying wildcard; the sole exception is the single-character pattern `%` alone, which
  builds a degenerate not-NULL predicate rather than a range. Every other wildcard-containing
  literal pattern yields no seekable range. **Corrected claim**: a *non-literal* (variable or
  parameter) pattern is not rejected outright as previously documented here - oracle-confirmed
  (`SHOWPLAN_XML` against a live instance) that the engine instead attempts an Index Seek with a
  runtime-computed range for this shape, via a separate mechanism from the literal-text-inspection
  path, even when the actual pattern turns out to have a leading wildcard at execution time. The
  loss-of-sargability claim for a non-literal `LIKE` pattern was wrong and the corresponding
  finding was removed rather than kept.

- **An expression-derived column (a view/derived-table/TVF SELECT-list expression referenced
  downstream) can never reach the bare-column-operand sargability gate above, because view/TVF
  expansion never substitutes a computed expression back down to a raw base column.** Expansion
  only ever adds the base table into the query tree; a reference to a computed output column binds
  to the expression itself. There is no optimizer rewrite that collapses a CAST/expression column
  back into a plain column reference, so this loss is permanent for the lifetime of the query tree,
  not merely "not yet proven seekable."

- **The catch-all `(Col = @p OR @p IS NULL)` optional-filter idiom cannot be rescued by the
  engine's own OR-to-seek rewrite (index union).** Index union is real and can turn some
  disjunctions into a seek-based plan, but it requires every branch of the OR to be a
  column-referencing comparison predicate; an `IS NULL` test against a parameter/variable tests
  the parameter's own value, not a column, and structurally disqualifies the whole disjunction from
  the gate before index union is even considered. The "one cached plan must suit every NULL/
  non-NULL state" cost is therefore structural, not merely a missed optimization opportunity.

- **Two differing column collations (not a literal-vs-column comparison, which coerces silently
  and for free) have no transparent rescue path - the engine either hard-fails compilation (Msg
  468, "Cannot resolve the collation conflict") once a coercibility algorithm run over both
  operands can't determine a winning collation, or proceeds to an implicit conversion.** This
  applies identically whether the two columns are directly compared or joined across a foreign
  key relationship with drifted declared collations - there is no case where the engine silently
  and correctly reconciles two genuinely different column collations at zero cost.

- **`TEXT`/`NTEXT`/`IMAGE` (legacy large-object types) can never appear in any index at all - not
  just as a key column (the same restriction MAX-typed `VARCHAR(MAX)`/`NVARCHAR(MAX)`/
  `VARBINARY(MAX)` columns already carry), but not even as a nonclustered index's INCLUDE column,
  where a MAX-typed column IS accepted.** Oracle-confirmed directly (Docker SQL Server 2022): `CREATE
  INDEX ... (col)` on a TEXT/NTEXT/IMAGE column raises Msg 1919 ("is of a type that is invalid for
  use as a key column in an index"), identical to a MAX-typed column; `CREATE INDEX ... INCLUDE
  (col)` on the same column raises a second, distinct error, Msg 1999 ("is of a type that is
  invalid for use as included column in an index") - confirmed a MAX-typed column does NOT raise
  this second error, so the two type families carry genuinely different, non-overlapping
  restrictions, not variants of the same fact.

- **A filtered index/indexed view's actual required-SET-options list, read from the engine's own
  compiled-in message text, has seven members: `ANSI_NULLS`, `ANSI_WARNINGS`, `ANSI_PADDING`,
  `ARITHABORT`, `CONCAT_NULL_YIELDS_NULL` (all required ON), plus `QUOTED_IDENTIFIER` (required ON)
  and `NUMERIC_ROUNDABORT` (required OFF), gated by a separate check.** Do not treat the
  seven-option list as uniformly reproducible on its own, though: `ARITHABORT OFF` alone was
  oracle-probed directly (real seeded data, a real filtered index AND a real indexed view) and
  demonstrably changed neither plan at all on this engine version/edition - the compiled-in
  message text names a broader set than this build's optimizer actually enforces for that one
  option, so it was deliberately NOT shipped as a rule despite appearing in the required list.
  `ANSI_PADDING OFF` alone, by contrast, WAS oracle-confirmed directly to degrade a filtered-index
  seek to a full clustered index scan (all other options left at their default) - the engine's
  message text and the observed plan behavior agree for this option, unlike ARITHABORT. Always
  oracle-probe each option's real plan effect individually before shipping it; the compiled-in
  required-options message is a candidate list to test against, not a source of truth on its own.

- **`TRY_CAST`/`TRY_CONVERT` are not a distinct expression-node type in the engine - they compile
  to the same node class as `CAST`/`CONVERT`, with one additional flag bit set at construction,
  layered on top of the ordinary CAST/CONVERT node shape.** This is structural evidence (not a
  directly-read single determinism-table entry) that `TRY_CAST` feeds the identical
  determinism-bitmask mechanism CAST's own DATEFORMAT-dependency classification uses, rather than
  being computed through some separate, potentially-more-lenient path - consistent with (not yet
  byte-level-proof of) the non-persisted-non-determinism premise this project's TRY_CAST-computed-
  column rule depends on.

- **`FOR SYSTEM_TIME` genuinely expands to a `UNION ALL` of the current-table and history-table
  branches** - read directly from the temporal-table transformation's own tree-construction
  sequence (two independently-bound branches, each wrapped in a Project, both passed to an
  explicit UNION ALL constructor). A current-side index with no structurally matching history-side
  index therefore degrades specifically to a full scan of the history-table branch, not some other
  access path - confirming the mechanism a shipped rule's cost claim depends on.

- **An `INDEX(...)` table hint hard-forces that single physical index with no cost-based
  fallback.** The forced-index id is read from a field stored directly on the access-path node
  itself, checked by a dedicated "is this index forced" predicate - not folded into the cost model
  as a strong preference the optimizer could still outbid. If the hinted index's own leading key
  column isn't bound, there is structurally no other access path available to that node.

- **A composite index cannot be range-seeked at all when the predicate set has no comparison on
  the index's own leading key column, even when a later key column is fully constrained.** Oracle-
  confirmed directly (Docker SQL Server 2022): a two-column composite index `(A, B)` compiles a
  `WHERE B = <value>` predicate to an Index Scan, while `WHERE A = <value>` on the identical index
  compiles to an Index Seek - confirming the mechanism `CompositeIndexLeadingColumnScanner`'s
  finding depends on (no predicate on the leading column forces a scan) directly from a real plan,
  not only from an unread engine-internal function.

- **`XML` parses to its own dedicated ScriptDom node
  (`XmlDataTypeReference`), never a `SqlDataTypeReference`.** Before this was
  handled explicitly, an XML column's type resolved to `null` (the same path
  `CURSOR`/`TABLE`/CLR-UDT types take) rather than `SqlTypeCategory.Xml` -
  same eventual Unknown verdict either way, but via the generic
  "operand-type-unresolved" reason instead of the more specific
  "out-of-model-category:Xml" one, and any future logic keyed on the actual
  category (rather than just null-checking) would have silently never seen
  Xml at all.

- **A selective XML index's own `CREATE SELECTIVE XML INDEX` never enforces the 900-byte key-length
  ceiling or the no-large-object restriction on a promoted path's declared `SQL_DATA_TYPE` - the
  check only fires later, at `CREATE XML INDEX ... USING XML INDEX ... FOR (path)` (a secondary
  selective XML index), because only then does the promoted path become an actual index key
  column.** Oracle-confirmed directly (Docker SQL Server 2025): a primary `CREATE SELECTIVE XML
  INDEX` with a promoted path declared `VARCHAR(MAX)` or `NVARCHAR(4000)` (well past 900 bytes)
  deploys with no error at all; building a secondary index over that same path then fails - Msg
  6391 ("is promoted to a type that is invalid for use as a key column in a secondary selective XML
  index") for the MAX-typed path, Msg 6395 ("The maximum key length is 900 bytes... has maximum
  length of N bytes") for any string type whose byte width exceeds 900 (`VARCHAR(901)`+,
  `NVARCHAR(451)`+ - the byte width doubles for the unicode types, matching `sys.columns.max_length`
  semantics). The boundary is exact: `VARCHAR(900)`/`NVARCHAR(450)` (900 bytes) deploy fine.
  Non-string promoted path types (`INT`, `BIGINT`, ...) never trigger either check.
  `VARBINARY`/`TEXT`/`NTEXT`/`DATETIME2` and other unsupported promoted-path types are rejected
  outright at the primary `CREATE SELECTIVE XML INDEX` statement itself (Msg 6375, "data type ...
  is not allowed") - a distinct, simpler, already-primary-time failure. The secondary-index-time
  failure (Msg 6391/6395) is itself atomic - `sys.indexes`/`sys.xml_indexes` confirmed the
  secondary index is never created - so the rejected state can never land in a live catalog
  either; the once-shipped `SelectiveXmlIndexValueColumnRuleId` rule built on this fact has since
  been removed as unreachable via `scan-db`, the same reachability gap as the memory-optimized
  structural restrictions above.

- **`REGEXP_LIKE` can produce a real Index Seek even when the pattern is a variable or parameter
  - the engine derives the seek range at runtime via dedicated range-bound intrinsics, not only at
  compile time from a literal.** Oracle-confirmed (Docker, SQL Server 2025 RTM-CU8, `SHOWPLAN_XML`)
  against an indexed column: a parameterized `REGEXP_LIKE(Col, @p)` compiles to an Index Seek whose
  bounds are computed per-execution from the parameter's actual value; the plan shape does not wait
  to know what the pattern will be. The range is built only from the part of the pattern up to the
  first quantifier or multi-character class: a missing anchor, a wildcard, a group, a trailing
  anchor or a top-level alternative met before that point forces an Index Scan even with a
  supporting index in place. Nothing after that point is examined, and the original predicate is
  applied only to the rows inside the range, so a seek returns fewer rows than a scan when the
  rest of the pattern allows a match outside the range. Oracle-confirmed on 2025 CU8, with default
  and `FORCESCAN` counts compared over every string of up to three letters from a small alphabet
  plus longer values: a top-level alternative after the stop (`^ab+|cd`, `^ab*|cd`), an optional
  class (`^[ab]?c`, `^a[ab]*`), and a single-character class repeated at least twice (`^a[b]{2}`,
  whose range is built from the repeated literal instead of the class character, and `^[b]{2}`)
  all lose rows, while `^ab`, `^[ab]+c`, `^[b]+c`, `^ab{2}` and `^ab+|^abc` lose none. An
  alternative without `^` can match anywhere in a value, so it loses rows even when its text
  starts like the range (`^a+|ab`). A single-character class with no repetition (`^[b]c`,
  `^a[b]c`) does not seek, and neither does one with nothing before it that may repeat zero times
  (`^[b]?`). The range
  upper bound can include the one value that is the last range character's successor (`c` for a
  range ending in `b`), and only under case-sensitive dictionary collations
  (`Latin1_General_CS_AS`, `Latin1_General_100_CS_AS` with or without `_SC` or `_SC_UTF8`, and
  `SQL_Latin1_General_CP1_CS_AS`). Case-insensitive, accent-insensitive and binary collations never
  include it, so `^[ab]?c$` and `^ab+|^ac$` lose `c` and `ac` there. Under the case-sensitive
  collations the lowercase successor is included whatever the case of the range character, an
  uppercase successor, a digit successor and `^[ab]?d$` are lost; `9` followed by `a` is included
  only in a non-Unicode column; for `SQL_Latin1_General_CP1_CS_AS` in a non-Unicode column the
  only value included is an uppercase successor of a lowercase last character of the literal
  prefix, and a value from `NVARCHAR`, `NCHAR` or a UTF-8 collation behaves like
  `Latin1_General_CS_AS` in an `NVARCHAR` column. Any longer value is lost under every collation.
  The loss does not depend on the data holding such rows today. A seek is not taken for a
  disjunction with a predicate that cannot seek, so `OR` with such a predicate loses nothing,
  while `OR` with a predicate that can seek still seeks and still loses rows. The `FORCESCAN` and
  `INDEX(0)` table hints give the scan result, `FORCESEEK` and `NOLOCK` leave the loss in place,
  and another condition on the same column (`LIKE 'ab%'`, `= 'cd'`, `IN (...)`) can leave nothing
  to lose. Fixed-length `CHAR` and `NCHAR` values are padded with spaces, so a value that must end
  exactly where an end-anchored alternative ends is not one the column stores. The counts were
  confirmed on `VARCHAR`, `NVARCHAR`, `CHAR` and `NCHAR` columns, including short ones, with
  Windows, SQL, binary and UTF-8 Latin1 collations. A repetition count too large for a 32-bit
  integer (`^ab{99999999999}`) compiles and runs, so it can appear in a real module.
  `REGEXP_LIKE`
  is a boolean predicate (like `CONTAINS`/`FREETEXT`), not a general scalar function: oracle-confirmed
  that `SELECT REGEXP_LIKE(...)` and any use of it as a value expression (`x = REGEXP_LIKE(...)`)
  both fail with the engine's own syntax error; only `SELECT ... WHERE REGEXP_LIKE(...)` is accepted,
  matching the existing MAX-argument finding above. This project's ScriptDom parser dependency parses
  it into its own dedicated predicate AST node, which the rule below is built against.

- **A filtered index whose filter is `col = literal` is matched by a query that compares the same
  column to a parameter when the same `WHERE` clause also restricts that column, with literals,
  to exactly the filter value.** The match is a constraint-implication test over the query's
  top-level conjuncts, not text equality, so the restatement may be `col = lit` (either order),
  a single-element `IN (lit)`, `BETWEEN lit AND lit`, or a pair `col >= lit AND col <= lit`
  (either operand order). A literal counts as the same value when it is the same number
  (`1`, `1.0` and `1.00` for `INT`, `DECIMAL` and `FLOAT` columns), or the same string once
  trailing blanks are dropped, and, under a case-insensitive collation, once case is ignored.
  Oracle-confirmed on SQL Server 2022 and 2025 by plan shape, and on 2022 with an `INDEX(...)`
  hint, which fails with Msg 8622 when the filtered index cannot be matched: the restated forms
  above run, while `IN` with a second
  value, `NOT IN`, `BETWEEN` or a range pair with a different bound, a lower bound alone, an
  exclusive bound, a `NVARCHAR` literal against a `VARCHAR` column, a different letter, and a
  different case under a case-sensitive or binary collation all fail with Msg 8622. Under
  `Turkish_*` collations `i` and `I` are different letters and do not restate each other; other
  letters' case does. An `NVARCHAR` column accepts the restatement with or without the `N` prefix.
  `filtered-index-parameter-mismatch` stays silent for the forms that run and reports the others.
  When the column's collation is unknown the rule stays silent for a case-only difference.

- **The same implication test covers every filter that is a conjunction of per-column ranges and
  not-null conditions, not only `col = literal`.** The query side contributes, per column, the
  intersection of its top-level conjuncts (the `WHERE` clause and the join conditions of the same
  query block, plus those of enclosing blocks): `=`, `<`, `<=`, `>`, `>=`, `<>`, `BETWEEN`, `IN`,
  `NOT IN`, `IS NULL`, `IS NOT NULL` and `OR` between conditions on one column. A comparison with a
  parameter or variable (any operator, `IN`, `BETWEEN`, `LIKE`) contributes only that the column is not
  null, never a range. The filter is matched when every column it constrains has its query set inside
  the filter set, so `Score > 990` is matched by `Score > @p AND Score > 995`, `Score >= 991`,
  `Score BETWEEN 991 AND 999` or `Score IN (995, 996)`, and not by `Score >= 990`, an `IN` list with a
  value outside the range, `Score > 995 OR Score IS NULL`, or `Score IS NOT NULL`. A list filter
  (stored as an OR of equalities) is matched by equalities and lists inside it; `Status <> 0` is two
  ranges and is matched by `Status > 0`, `Status = 5`, `Status IN (1, 2)` or `Status <> 0`, not by
  `Status >= 0` or an `IN` list containing 0; `col IS NOT NULL` is matched by any comparison of the
  column, including one with a parameter, and not by `col = @p OR col IS NULL`; a filter naming several
  columns needs every one of them constrained. A filter containing an `OR` across columns, a function or
  a column-to-column comparison is never matched. Plan-confirmed on SQL Server 2022 and 2025 with an
  `INDEX(...)` hint (Msg 8622 when the filtered index cannot be matched) and by the unmatched-indexes
  warning in the unhinted plan, which names the index exactly when it is not matched. A disabled
  filtered index is never offered as a loss. The finding
  fires only when the parameter is what blocks the match: the other columns of the filter must be implied
  once every parameter comparison on them is read as a literal inside the filter. Reached through a view
  or derived table the column is not analysed, because the inner conditions can restate the filter, and
  a literal of another type than the column (a number against a string column, a string against a number,
  an out-of-range or fractional number against an integer column) or an expression is read as unknown.

- **A `CASE`, `IIF`, `COALESCE`, `NULLIF` or `CHOOSE` that the engine folds down to one bare column
  keeps the index seek on that column.** Plan-confirmed on SQL Server 2022 and 2025, and
  `FORCESEEK` confirmed (Msg 8622 absent) on 2022: `IIF`, searched and simple `CASE` whose
  condition is a comparison of two numeric literals (or an `AND`, `OR` or `NOT` of those, where a
  false `AND` operand or a true `OR` operand settles the whole condition even beside a variable)
  fold to the chosen branch, so `IIF(1 = 1, col, 0) = 5` and `CASE WHEN 1 = 0 THEN 0 ELSE col END
  = 5` seek; `CASE`, `IIF` and `COALESCE` whose every result is the same column seek even under a
  variable condition (`CASE WHEN @i = 1 THEN col ELSE col END`, `COALESCE(col, col)`, nullable
  columns included); `CHOOSE` with a literal index in range reduces to that argument;
  `NULLIF(col, NULL)` reduces to `col`; and `CAST(ISNULL(notnull, 0) AS BIGINT)` and
  `CAST(IIF(1 = 1, col, 0) AS BIGINT)` follow whatever the bare `CAST(col AS BIGINT)` does. The
  branches that are not chosen must not change the result type of the expression: `NULL`, the same
  column, a numeric literal beside a numeric column, or a non-national string literal beside a
  numeric or string column keep the seek; a numeric literal beside a string column
  (`IIF(1 = 1, varchar_col, 0)`) or an `N'..'` literal beside a `VARCHAR` column converts the column
  and scans. A variable condition (`IIF(@i = 1, col, 0)`), a `CASE` without `ELSE` under a variable
  condition, any other function on the column inside a branch, a different second column in
  `COALESCE`, a variable or non-`NULL` second argument of `NULLIF`, a variable `CHOOSE` index, and
  `COALESCE(col, 0)` even over a `NOT NULL` column all scan, and `function-wrapped-column` and
  `cast-or-convert-on-column` keep reporting them. `ISNULL(nullable, nullable)` also scans.
  Separately, `CAST(int_col AS SMALLINT)`, `CAST(int_col AS TINYINT)` and `CAST(int_col AS
  DECIMAL(5,2))` scan on both servers (plan: `CONVERT(smallint, col)` as a residual predicate)
  although `CAST(int_col AS DECIMAL(10,2))`, `FLOAT`, `BIGINT` and `INT` seek.

- **Stacked `CAST`/`CONVERT` layers are folded from the inside out before the seek test, and one
  surviving layer is the most a seek can look through.** `FORCESEEK` confirmed (Msg 8622 absent or
  present) on SQL Server 2022: a layer whose target type equals the type directly beneath it is
  dropped, so `CAST(CAST(bigint_expr AS BIGINT) AS BIGINT)` and `CAST(CAST(nullable_int AS INT) AS
  BIGINT)` leave a single conversion and seek, `CAST(CAST(nullable_varchar AS VARCHAR(20)) AS
  NVARCHAR(20))` seeks on a Windows-collated column, and `TRY_CAST` folds like `CAST`. A layer
  directly over a `NOT NULL` column survives even when the types match, a layer with a style
  argument or an explicit `COLLATE` survives, and two layers that change the type
  (`CAST(CAST(int_col AS BIGINT) AS DECIMAL(20,0))`, `CAST(CAST(not_null_int AS INT) AS BIGINT)`)
  scan. The same folding applies to a conversion exposed through a view or derived table. A
  comparison against a variable of a different type does not add a second conversion over a single
  `CAST`: `CAST(int_col AS SMALLINT) = @int_variable`, `CAST(int_col AS BIGINT) = @decimal_variable`
  and `CAST(datetime_col AS DATE) = @datetime_variable` all seek.

- **A constant `TOP (<expression>) PERCENT` that folds to 100 returns every row and, in a derived
  table or view, drops the `ORDER BY` exactly as `TOP (100) PERCENT` does.** Confirmed on SQL
  Server 2022 and 2025 by row counts over 1000 rows and by plan (a plain scan, no `Sort` or `Top`):
  `50+50`, `(50)+(50)`, `200/2`, `201/2`, `25*4`, `101-1`, `99.9+0.1` and `+100` return all 1000
  rows, while `199/2` returns 990 and `1/3*300` returns 0. Division between two integers
  truncates (`201/2` is 100, `199/2` is 99), a division with a decimal operand is not folded here,
  and a variable (`TOP (@p) PERCENT`) keeps the `Sort` and `Top`. `view/top-percent-order-by-no-op`
  and `bare-top-no-order-by` therefore treat a foldable constant like the literal 100. `OFFSET 0
  ROWS` without `FETCH` removes no row but the engine keeps its `Sort` in these builds, and the
  consumer still gets no ordering guarantee, so `view/order-by-not-guaranteed` keeps reporting it.

- **`LEFT(int_expr, n)` and `RIGHT(int_expr, n)` over an integer argument are `VARCHAR(min(n, w))`,
  where `w` is the text width of the integer type (`TINYINT` 4, `SMALLINT` 6, `INT` 12, `BIGINT`
  24).** Confirmed on SQL Server 2022 and 2025 by `sys.dm_exec_describe_first_result_set`
  (`LEFT(CAST(12345 AS INT), 2)` is `varchar(2)`, `LEFT(..., 20)` is `varchar(12)`, `RIGHT(CAST(1 AS
  BIGINT), 30)` is `varchar(24)`) and by values: `DECLARE @a VARCHAR(2) = LEFT(@i, 2)` keeps `12`
  and `@b VARCHAR(3) = RIGHT(@i, 3)` keeps `345`, so assigning them into a target that holds the
  count loses nothing, while `@g VARCHAR(1) = LEFT(@i, 2)` and `@c VARCHAR(2) = LTRIM(@i)` do lose
  characters. A non-literal count (`LEFT(@i, @n)`) and a count of 0 or a decimal literal give the
  full width (12 for `INT`) or width 1; only the literal positive count is typed here.
  `SUBSTRING` of an integer is a compile error (Msg 8116) and is not typed.

- **An indexed computed column is matched by comparing normalized expression trees, and the stored
  definition is already normalized: `CAST(a AS BIGINT)` is stored as `CONVERT([bigint],[a])`, and
  `IIF(c, x, y)` as `case when c then x else y end`.** Confirmed on SQL Server 2022 and 2025 from
  `sys.computed_columns` and by plans (`FORCESEEK` on the computed column's index). A predicate
  seeks the computed column's index when it is the same tree as the definition up to these
  equivalences: `CAST` and `CONVERT` with no style or style 0; `IIF`, searched `CASE` and simple `CASE`
  (`CASE a WHEN 1 THEN ..` equals `CASE WHEN a = 1 THEN ..`), with an absent `ELSE` equal to `ELSE
  NULL`; `<>` equal to `!=`; `COALESCE`, `NULLIF`, unary minus, `IS NULL`, `AND` and `OR` compared
  operand by operand; and a decimal literal compared by its text. It does not seek when the operand
  order differs (`1 + a` against `a + 1`, `1.5 * n` against `n * 1.5`, `1 < a` against `a > 1`), the
  literal scale differs (`1.50` against `1.5`), the `WHEN` branches are in another order, the
  `COALESCE` default differs, or `CONVERT` carries a style other than 0 for the index of the
  computed column. For a boolean definition the engine also matches `AND` operands in any order and
  grouping, `=` with its sides swapped, a negation pushed inward (`NOT a > 1` for `a <= 1`, and De
  Morgan: `NOT (a = 1 AND b = 2)` for `a <> 1 OR b <> 2`), and `SUBSTRING(s, 1, n)` for `LEFT(s, n)`
  in either direction; it does not match `OR` operands in another order, `<>` with its sides swapped,
  or `1 < a` for `a > 1`. The scanner applies the same normalization. A predicate side is also
  rescued by an indexed computed column when it is a `LIKE`, `<>`, `IN` or `NOT IN` comparison, but
  not under `NOT LIKE`, and `RIGHT(s, n)` matches only a `RIGHT(s, n)` definition. A string literal
  matches only a literal of the same national or non-national kind, and an explicit `COLLATE` must
  match the definition's.

- **Any deterministic computed column with the same definition replaces a matching expression, indexed
  or not.** Confirmed in executed plans on SQL Server 2022 and 2025. The rewrite is structural and picks
  the first such column; a seek is regained only when that column leads an enabled index. When the
  matching column is unindexed, or indexed only as a non-leading key, the expression loses the seek for
  every comparison kind, `<>`, `IN` and `OR` included, whether or not the column is persisted. A
  non-deterministic definition is never matched. A cast or convert that matches such a column and would
  have reached an index on its base column is reported; one whose base column has no index to lose is
  not.

- **Whether an implicit string conversion keeps the seek follows the engine's conversion rules, not a
  list of cases.** Confirmed in executed plans on SQL Server 2022 and 2025 across `char`, `varchar`,
  `nchar` and `nvarchar` columns and operands, SQL, Windows and binary collations, several lengths and
  explicit `COLLATE` clauses. A large-object operand never seeks. Within one string family an equal
  collation seeks only against a large-object target. Crossing from non-Unicode to Unicode keeps the seek
  only when both collations are binary of the same kind or are the same Windows collation; Unicode to
  Unicode keeps it when the collation change preserves the ordering. An explicit `COLLATE` on the
  operand is evaluated the same way.

- **`index/key-lookup-prone` does not count a column whose only references are in a top-level `WHERE`
  conjunct that the engine folds to true.** On SQL Server 2022 and 2025 the plan stays an index seek with
  no key lookup for `col IS NOT NULL` and `NOT (col IS NULL)` on a column that cannot be NULL (declared
  `NOT NULL`, or nullable under a trusted single-column `CHECK (col IS NOT NULL)`), for a disjunction on
  such a column whose ranges cover every value (`c > 0 OR c <= 0`, `c = 1 OR c <> 1`, `c > 0 OR c <= 1`),
  for a disjunction containing `col IS NOT NULL`, and, on a nullable column, for ranges that cover every
  value together with `col IS NULL`. `c > 5 OR c < 5`, a nullable column without the `IS NULL` arm, `c = c`,
  `c > 0`, `(e > 0 OR e IS NULL)`, the column also selected or compared elsewhere, and a statement with a
  join all keep the lookup, and the rule keeps reporting them. A range implied by a `CHECK`
  (`K < 100` under `CHECK (K BETWEEN 0 AND 99)`) folds on a session temporary table but keeps the lookup
  on a permanent table, so it is not treated as folded. A `CASE` branch under a constant-false condition is
  not recognised; the rule still reports it.

- **A wrapped column that leads no index loses no seek, so the wrap is not reported.** With
  `FORCESEEK` on a table whose column has no index, `col = 'a'` and `LTRIM(col) = 'a'` both fail with
  Msg 8622 (no plan can seek), and the same holds for arithmetic, `UPPER` and a view column that wraps
  the base column. The seek-loss rules (`function-wrapped-column`, `cast-or-convert-on-column`,
  `column-arithmetic`, `leading-wildcard-like`, `regexp-pattern-no-literal-prefix`, `case-fold-on-column`,
  `date-function-on-column`, `charindex-or-left-on-column`) and the expression-derived column rule publish a
  finding only when the catalog shows an index on the column (for a derived column, on at least one
  underlying base column); a column the catalog cannot resolve is treated the same way.

## Predicate survival (normalization/simplification)

Scope note for `detection-tasklist.md`'s top open item. Every predicate
scanner in `src/SilentScan.Core/Predicates/` reads a `WHERE`/`HAVING`/`ON`
tree exactly as parsed and decides sargability leaf-by-leaf; none of them
ask whether the engine's own normalize/simplify pass (bind → derive type →
**normalize/simplify** → sargability → plan) would rewrite or eliminate that
leaf before sargability is ever evaluated on it. `LiteralComparisonFolder`
is the only existing normalization-shaped code in the tree, and it is
deliberately narrow by its own doc comment: literal-vs-literal only, no
AND/OR propagation, NULL excluded outright. Nothing composes it across a
boolean tree.

### Boolean-tree shapes that need contradiction/tautology detection

Three-valued logic (`TRUE`/`FALSE`/`UNKNOWN`) is ANSI SQL, not an
engine-specific fact, and governs every shape below: `UNKNOWN AND TRUE =
UNKNOWN`, `UNKNOWN AND FALSE = FALSE`, `UNKNOWN OR TRUE = TRUE`, `UNKNOWN OR
FALSE = UNKNOWN`, `NOT UNKNOWN = UNKNOWN`. A `WHERE`/`ON` clause keeps a row
only when the whole condition evaluates `TRUE` - `UNKNOWN` is treated exactly
like `FALSE` at the top level, but NOT inside a nested AND/OR, where it
propagates per the table above instead of collapsing early. Any contradiction
checker has to reason in three values, not two, or it will misclassify the
NULL case.

1. **Same-column AND contradiction, non-nullable-safe only.** `x = 1 AND x =
   2` is unconditionally `FALSE` regardless of whether `x` is NULL (`NULL =
   1` is `UNKNOWN`, `UNKNOWN AND anything-but-TRUE` is never `TRUE`) - safe
   to fold without a nullability check. Range contradictions (`x > 5 AND x <
   3`) fold the same way. This is the highest-confidence, lowest-effort
   shape: pure literal-bound reasoning per column, no NULL case to get
   wrong.
2. **OR tautology - NULL-unsafe, the shape to get right first.** `x = 1 OR x
   <> 1` looks like a tautology but is NOT one: when `x IS NULL`, both sides
   evaluate `UNKNOWN`, so the whole OR is `UNKNOWN`, not `TRUE`, and the row
   is excluded. A tautology fold is only safe when the column is provably
   non-nullable (from the catalog) or when an explicit `x IS NULL` branch is
   already OR'd in alongside the complementary-literal branches. Folding this
   wrong is a false negative in the OPPOSITE direction from the rest of this
   project's precision bias would predict: declining to fold is always safe
   here, folding without the nullability check is the unsafe direction.
3. **`IS NULL`/`IS NOT NULL` interaction with a same-column AND.** `x = 1
   AND x IS NULL` is unconditionally `FALSE` the same way shape 1 is (`x = 1`
   is `FALSE` or `UNKNOWN`, never `TRUE`, whenever `x IS NULL` is `TRUE`) -
   safe to fold without a nullability check, same confidence tier as shape 1.
4. **Redundant-branch absorption inside an already-flattened AND.** `x = 1
   AND (x = 1 OR y = 2)` - the inner OR is redundant given the outer
   conjunct, but the outer `x = 1` itself is untouched and still reaches
   sargability normally. This matters to `CatchAllPredicateScanner`: an
   equivalent outer equality absorbs its narrow `(Col = @p OR @p IS NULL)`
   idiom, so the latter no longer causes a scan. The normalizer marks only
   the inner disjunction eliminated, using exact supported scalar identity
   and the equality's commutative form; the outer conjunct remains live. Static and
   execution-plan tests confirm the resulting equality seeks.
5. **Subquery flattening changing a predicate's effective scope.** A
   correlated `EXISTS`/`IN`/scalar subquery predicate can be flattened by the
   engine into a join, at which point a condition that looks like it lives
   "inside the subquery" for AST-scoping purposes is evaluated at the outer
   query's row source instead. Audited after the normalization module shipped:
   `TypedPredicateExtractor` and `NonSargablePredicateScanner` already enter
   every nested `QuerySpecification` with a fresh FROM scope and a fresh
   condition-local normalization set, so no finding crosses the subquery
   boundary or relies on the flattened placement. `NotInNullableSubqueryScanner`
   separately resolves its correlated-NULL check in the subquery's native
   scope. No shipped rule needs a flattening-specific suppression.
6. **Constant folding across a function/arithmetic wrap.** `x + 0 = 5` is
   algebraically foldable to `x = 5`, which WOULD be sargable - but nothing
   in the engine's normalize/simplify pass has been confirmed (oracle or
   otherwise) to actually perform this specific rewrite for an *indexed*
   column before cost-based optimization. The dedicated oracle probe now
   confirms `x + 0 = 5` does not seek an indexed integer column, so the
   existing arithmetic-wrap finding remains correct and no suppression is
   warranted. `LiteralComparisonFolder` remains deliberately limited to
   literal-vs-literal arithmetic.

### CHECK-constraint/NOT-NULL predicate contradiction

`CheckConstraintPredicateContradictionRuleId`/`NotNullPredicateContradictionRuleId`
(`src/SilentScan.Core/Predicates/CheckConstraintPredicateContradictionScanner.cs`).
Oracle-confirmed directly (Docker SQL Server 2025, module-body compilation, not
ad-hoc batches): a `WHERE`/(UPDATE/DELETE) predicate that literal-compares a
column against a value provably outside a trusted, enabled, single-column
numeric `CHECK` constraint's own `AND`/`OR`/`BETWEEN`-built interval compiles
to a bare `Constant Scan` - the same plan shape as a literal `WHERE 1 = 0` -
confirmed for a single comparison, an `AND`-combined range, an `OR`-combined
domain, a `BETWEEN`-shaped query predicate, an `OR`-of-two-disjoint-ranges
query predicate, and a nullable column carrying a trusted CHECK (the fold
doesn't require `NOT NULL`, since a three-valued-logic comparison already
excludes NULL rows independent of the constraint). The identical fold also
happens for `IS NULL` against a column the catalog declares `NOT NULL`,
independent of any CHECK constraint. Confirmed NOT to fold - and the scanner
never fires - when: the CHECK constraint is `NOT TRUSTED` (`WITH NOCHECK`,
never revalidated - `sys.check_constraints.is_not_trusted`); the query
predicate compares against a session variable/parameter rather than a
literal (unknown at compile time to the module, unlike ad-hoc-batch simple
parameterization which is a separate, session-level effect this scanner
doesn't need to reason about since it only reads module source text); or an
`OR`'s other branch doesn't itself contradict (three-valued `OR` semantics -
only proven when every disjunct is independently proven unsatisfiable, exactly
mirroring the existing `PredicateSurvivalAnalyzer.Classify` `OR` rule).

Scope narrowed deliberately to keep every finding inside the exact shape
oracle-confirmed above: only single-column `CHECK` constraints built purely
from `AND`/`OR`/`BETWEEN` over column-vs-numeric-literal comparisons are
folded into a trusted interval (reusing `NumericValueRangeSet`, the same
interval algebra `PredicateSurvivalAnalyzer` already uses for its own
same-predicate contradiction detection). A `CHECK` constraint that spans more
than one column, compares against a string/date literal, calls a function, or
uses an `IN` list contributes no interval and is silently skipped - not
because the optimizer wouldn't fold some of those shapes too, but because this
project's precision bar requires a shape actually oracle-confirmed before
shipping it, and string/date-domain folding needs its own value-set lattice
design (a `Required`/`Excluded` set with `AND`/`OR`-aware union/intersect,
distinct from the numeric range algebra) not yet built. `WHERE`/`JOIN ... ON`
positions other than a top-level `SELECT`/`UPDATE`/`DELETE` `WHERE` clause
(`HAVING`, `JOIN ... ON`) are excluded too: an unsatisfiable `INNER JOIN ON`
predicate does make the whole join empty (same claim), but an `OUTER JOIN ON`
predicate does not - it still preserves null-extended rows from the
non-null-supplying side - and disentangling that per-join-kind case wasn't
worth mixing into this pass.

A trusted, enabled, not-`NOT FOR REPLICATION` `CHECK` constraint over a single
column whose top-level conjunct is `col IS NOT NULL` or `NOT (col IS NULL)`
(any parenthesization and nesting of the `AND`) makes a nullable column
effectively `NOT NULL` for `x NOT IN (SELECT col ...)`: SQL Server 2022 and 2025
build a `Right Anti Semi Join` with no `col IS NULL` arm, exactly as for a
declared `NOT NULL` column, and an insert of `NULL` fails with error 547.
`not-in-nullable-subquery` therefore stays silent for that column unless the
column is on the null-supplied side of an outer join. The engine keeps the
`IS NULL` arm, and the rule keeps reporting, for a `CHECK` with no such
conjunct (`col > 0`, `col IN (..)`, `ISNULL(col, 0) >= 0`), with the test only
inside an `OR`, spanning a second column (`col IS NOT NULL AND other > 0`),
declared `NOT FOR REPLICATION`, added `WITH NOCHECK`, or disabled. An `OR`
whose other members are constant-false comparisons of integer or plain ASCII string literals
(`col IS NOT NULL OR 1 = 0`, `NOT (col IS NULL OR 1 = 0)`) is treated as the remaining member, because the
engine drops the arm for it too; `OR 1 = 1`, `OR col <> col` and a second live disjunct keep the arm.

### Shipped rules that assume a predicate reaches the optimizer as written

Every one of these treats each `FlattenAnd`-split leaf (or, for
`TypedPredicateExtractor`, every `BooleanComparisonExpression` node reached
by a generic tree walk with no AND/OR awareness at all) as independently
sargability-relevant, with no check for whether shapes 1-3 above would
eliminate that leaf, or the branch it lives in, before the optimizer ever
scores it:

- `TypedPredicateExtractor` (`src/SilentScan.Core/Predicates/TypedPredicateExtractor.cs`) -
  closed: every `BooleanComparisonExpression`/`BETWEEN`/`LIKE`/`IN`/`= ANY`
  leaf checks `ModuleWalker.IsDeadPredicate` before it is classified, and that
  flag is populated from the same `PredicateSurvivalAnalyzer.FindDeadComparisons`
  call `NonSargablePredicateScanner` uses, for every `WHERE`/`HAVING`/JOIN
  search condition (`ModuleWalker.WithPredicateLocation`). This is the shared
  per-predicate typed-comparison feed every sargability/conversion finding
  stream is built from, so the fix below closes it too - confirmed end-to-end
  with a dedicated regression test rather than assumed from the wiring alone.
  A `MERGE` statement's `ON`/`WHEN` search conditions are not covered by this
  push (`ExplicitVisit(MergeSpecification)`/`ExplicitVisit(MergeActionClause)`
  never call `WithPredicateLocation`) - a narrow, separately-scoped gap shared
  identically by `NonSargablePredicateScanner`'s own `MergeStatement` handling
  (it always passes `dead: false` there too), not unique to this extractor.
- `NonSargablePredicateScanner` (`src/SilentScan.Core/Predicates/NonSargablePredicateScanner.cs`) -
  closed: every predicate location now runs its flattened condition through
  the same-column-AND/`IS NULL`/range contradiction detector first and skips
  a leaf the detector marks dead before classifying it as non-sargable.
- `CatchAllPredicateScanner` - closed for its own narrow
  `(Col = @p OR @p IS NULL)` idiom via the same dead-comparison check; still
  has no general OR-tautology sweep across an unrelated hand-written
  `x = @p OR x <> @p` guard elsewhere in the same clause, but that shape isn't
  this scanner's own claim to make.
- `DuplicationScanner` - its own `DuplicationRedundantAndConditionRuleId`/
  `DuplicationMutuallyExclusiveAndConditionRuleId` findings independently
  implement the column-vs-literal same-column contradiction/redundancy check
  (shape 1) directly against numeric bounds; only its separate
  "always true/false literal comparison" check stays literal-vs-literal only,
  which is its own documented scope, not a gap.
- `PartialCompositeForeignKeyJoinScanner` - closed: a `WHERE`-side
  contradiction now short-circuits the finding before the JOIN's column-pair
  coverage is even inspected.
- `TypedPredicateExtractor` - with `SET NUMERIC_ROUNDABORT ON` possibly in effect, a write
  that rounds a decimal, money or numeric-text value into a narrower decimal, and a decimal
  multiplication or division whose result scale is cut, are not reported as silent digit
  loss: such a statement raises Msg 8115, or, with `ANSI_WARNINGS` off, stores NULL, and in
  neither case does it keep the rounded digits. A `TRY_CAST`/`TRY_CONVERT` to a narrower
  decimal returns NULL and, like an explicit `CAST` (which raises), is not a write the rule
  reports at all. That `TRY_CAST`/`TRY_CONVERT` is the subject of its own rule,
  `write-loss/numeric-roundabort-try-conversion-null`: with `NUMERIC_ROUNDABORT` certainly ON
  at the statement (set earlier on every path of the module, not inherited from the caller),
  converting a DECIMAL, NUMERIC, MONEY or SMALLMONEY column or variable to DECIMAL or NUMERIC
  with fewer decimal places than the source has (a bare `DECIMAL` target has none) returns
  NULL for every row, including 0 and 1.5, with no error and no warning, also with
  `ANSI_WARNINGS` and `ARITHABORT` off, and with a `CONVERT` style. The same scale or a
  wider one, the setting off, turned off again, set only on some paths or after the
  statement, a FLOAT source and an integer or money target keep their values; the plain
  `CAST` raises instead. A view, inline function or table (computed column) defined while the
  setting is on is not reported: the setting of the session that later reads it applies, and a
  default session returns the rounded values. Checked on SQL Server 2022 and 2025. Addition and subtraction never cut the scale this way, float or real
  sources into a decimal and decimal into an integer or money still round silently and stay
  reported. The setting is read at the statement that contains the expression: a `SET` after
  an earlier write does not apply to it, a `SET` that only some paths reach (taken or not)
  makes the statement unreported because it may raise, a `SET` made before a loop's later
  iteration reaches the earlier statements of the loop, a `SET` made in a `TRY` block
  reaches the `CATCH` block only when a later statement or loop condition in that block can
  still raise, and a `SET` made by a called procedure is restored when it returns. A
  setting made by a calling procedure is not visible to the called module. Checked on SQL
  Server 2022 and 2025.
- `TransactionHygieneScanner` - `SET ANSI_DEFAULTS` is followed like
  `SET IMPLICIT_TRANSACTIONS`: ON starts implicit transactions and OFF stops them
  (checked on SQL Server 2022 and 2025 with `@@TRANCOUNT` after the procedure
  returns), alone or in a list such as `SET ANSI_DEFAULTS, IMPLICIT_TRANSACTIONS ON`.
  The same switch also changes `CURSOR_CLOSE_ON_COMMIT`, `ANSI_WARNINGS`,
  `ANSI_PADDING`, `ANSI_NULLS` and `ANSI_NULL_DFLT_ON`, but not `ARITHABORT`,
  `CONCAT_NULL_YIELDS_NULL` or `NUMERIC_ROUNDABORT`. A procedure restores the
  caller's setting when it returns, so a `SET` inside a called procedure does not
  carry into the caller; the open transaction it may leave does.
- `PartialCompositeForeignKeyJoinScanner` - a key pair also counts as honored
  when the referenced column is compared bare with an expression that reads only
  the child table's own columns (plus literals and variables), built from
  arithmetic, `CAST`/`CONVERT`, `COALESCE`, `NULLIF`, `ISNULL` and built-in
  functions the engine marks deterministic, with no `COLLATE` clause and no
  subquery. A referenced key is unique, so one value of the referenced column
  matches at most one referenced row - but only while the comparison keeps the
  key column's own equality. That holds within the integer, decimal, approximate
  (key column FLOAT or REAL), date/time and string-with-identical-collation
  groups, and between integer and decimal (checked for every such key and
  operand type combination at compatibility levels 110 to 170 on both servers).
  A non-Unicode key under a SQL collation (`SQL_...`) compared with a Unicode
  operand is not proven: the key is converted to Unicode first, and two
  spellings that the SQL collation keeps apart, such as `'ss'` and `CHAR(223)`,
  become one value, so one Unicode operand matches both; the same holds for an
  `N'...'` literal or an `NVARCHAR` variable or parameter compared with such a
  key. Windows, binary, double-byte and UTF-8 collations convert without
  merging any key (checked over every one- and two-byte value for a sample of
  Windows, binary and double-byte collations, and over every character of the
  basic plane for a UTF-8 collation) and stay proven; a Unicode key against a
  non-Unicode operand also stays proven. A pair is also equated when the
  conditions that filter the join connect the referenced column of the joined
  referenced alias with the child column of the joined child alias through a
  chain of equalities over any other source: a second alias, a temporary table, a
  table variable, a derived table, a common table expression, an `APPLY`, a view
  or an outer query's alias. A column passed through on the way must not be of a
  type or collation that merges distinct key values. Each column in a chain is
  identified by its alias and name, and an unqualified name belongs to a table
  only when exactly one table in the `FROM` clause exposes it. The conditions
  that filter the join are its own `ON`, the `ON` of every inner join, the
  `WHERE` clause, and the `ON` of an outer join whose NULL-supplied side one of
  those conditions reads. A constant, variable or child-row expression compared
  with a column connected to the referenced column in that way counts as
  compared with the referenced column; the child-row expression itself must read
  the joined child alias and no other source. A comparison with a constant or
  variable is still not checked for type compatibility apart from that Unicode
  case. When another alias of the child table has the whole key equated with the
  referenced row only through the joined child alias, the joined child alias is a
  step in that chain and is not reported. It does not hold when the key column
  is converted to a coarser type (a VARCHAR key compared with an INTEGER
  expression matches `'1'` and `'01'`, a BIGINT or DECIMAL key compared with a
  FLOAT expression matches every value the float rounds together, a key under a
  case-sensitive collation compared under an explicit case-insensitive
  `COLLATE` matches `'A'` and `'a'`), so those joins are still reported. The
  null-safe idiom `x = y OR (x IS NULL AND y IS NULL)` over exactly the two bare
  columns equates them like `=` does: a unique key holds one row per value
  including NULL, so it still matches at most one row (any further disjunct, or
  `p.b IS NULL` alone, matches every NULL-keyed row and is still reported). A
  self-referencing key can be read in either direction between two aliases of
  the table: a join that equates the whole key in one direction is not reported,
  and a partial one is reported once. Such a key is never proven through an
  expression, so those joins are still reported.
- `QueryAntiPatternScanner` - closed for its `HAVING`-derived
  (non-aggregate-`HAVING`-predicate) and join-column-derived
  (`MERGE ... USING` non-unique-source, `DISTINCT`-masking join-fan-out)
  checks; each now runs the same dead-comparison/unsatisfiability check
  before reporting.
- `NonUniqueUpdateSourceScanner`, `NotInNullableSubqueryScanner` - both already
  short-circuit on an unsatisfiable `WHERE`/search condition before reporting;
  closed.
- `JoinKeyUniqueness` - closed: `NonUniqueUpdateSourceScanner`'s own
  join-inspection path (`UPDATE ... FROM ... JOIN`) checked the statement's
  `WHERE` clause for unsatisfiability but never the join's own `ON` clause,
  unlike its `MERGE ... USING` sibling in `QueryAntiPatternScanner`, which
  already did. Oracle-confirmed (Docker SQL Server 2025): an `UPDATE ... FROM
  t INNER JOIN s ON t.Id = s.Id AND s.Id = 1 AND s.Id = 2` (a same-column
  contradiction inside the `ON` clause, not the `WHERE` clause) updates zero
  rows regardless of how many non-unique rows `s` has for a given `Id` - the
  join never produces a match at all, so the "non-unique source could
  duplicate-update the target row" claim was moot. Fixed:
  `NonUniqueUpdateSourceScanner.InspectJoin` now runs the same
  `PredicateSurvivalAnalyzer.IsUnsatisfiable` guard over `join.SearchCondition`
  that its `WHERE`-clause and `MERGE`-source siblings already use.

### Rule-by-rule survival verdicts

The rules below carry the highest-falsifiability claims (a `never`/`forces`/
`cannot`/`only` absolute about a predicate's shape) among rules whose
rationale involves a comparison, predicate, or sargability/index-seek claim.
Each is checked against the contradiction/tautology detector above:
**Survives** (the trigger shape can't be normalized away), **At-risk** (a
plausible rescue exists and isn't guarded against yet - a real candidate
false positive), or **Needs oracle check** (plausible on paper, not
confirmed against a live instance).

**At-risk:**

- `COMPOSITE_INDEX_LEADING_COLUMN` - oracle-confirmed (Docker SQL Server): a
  same-column literal contradiction anywhere in the `WHERE` clause - even on a
  column completely unrelated to the composite index in question - compiles
  to a bare `Constant Scan` with no `Table Scan`/`Index Scan`/`Index Seek`
  operator at all (`SELECT * FROM t WHERE ColB = 5 AND ColC = 1 AND ColC = 2`
  against a table with a nonclustered `(ColA, ColB)` index, `ColC` unindexed
  and unrelated: plan is `Constant Scan`, versus `Table Scan` for
  `WHERE ColB = 5` alone). `CompositeIndexLeadingColumnScanner`'s "this index
  can never be seek-used for this predicate, forcing a scan" claim was moot
  once any such contradiction made the branch dead - the predicate never
  reaches any table or index at all, so there was no scan to have forced.
  Fixed: `CompositeIndexLeadingColumnScanner.cs` now carries a
  `PredicateSurvivalAnalyzer.IsUnsatisfiable` guard over the whole `WHERE`
  clause, the same pattern `PartialCompositeForeignKeyJoinScanner` and
  `NonUniqueUpdateSourceScanner` already use, and suppresses the finding
  whenever it fires.

**Survives (selected, representative of the rest of the reviewed set):**

- `CAST_CONVERT_ON_COLUMN`, `FUNCTION_WRAPPED_COLUMN`, `COLUMN_ARITHMETIC`,
  `DATE_YEAR_ON_COLUMN`/date-part family, `CASE_FOLD_ON_COLUMN`,
  `CHARINDEX_PREFIX_MATCH`/`LEFT_PREFIX_MATCH` (all `NonSargablePredicateScanner`
  Tier-1 findings), and `SCAN_FORCED`/`RANGE_SEEK`/`Verdict.Unknown`
  (`TypedPredicateExtractor`'s typed-comparison feed) - previously at-risk:
  the contradiction detector's column-identity match only recognized a bare
  column reference as an operand, so `CAST(x AS int) = 1 AND CAST(x AS int) = 2`
  was invisible to it on either side of an AND and both wrapped-column
  findings still fired on a branch that can never return a row. Fixed by
  widening `PredicateSurvivalAnalyzer`'s `GroupByColumn`/`TryGetColumnKey` to
  recognize an identical wrapping expression (same `CAST`/`CONVERT` target
  type, same function, or same-literal-arithmetic, over the same inner
  column) as the same grouping operand, not just an identical bare column;
  `TypedPredicateExtractor` needed no separate change since it already reuses
  this analyzer's verdict via `ModuleWalker.IsDeadPredicate`.
- Same wrapped/bare-column `NonSargablePredicateScanner`/`TypedPredicateExtractor`
  findings as above, for the OR-shaped case - previously at-risk: an `OR`
  branch whose numeric range is already fully covered by an earlier `OR`
  branch on the same column (e.g. `Col >= 3 OR Col > 5`) is provably
  redundant, but the dead-predicate detector had no subsumption check, only
  contradiction/tautology. Fixed by adding `NumericValueRangeSet.IsSubsetOf`
  and `PredicateSurvivalAnalyzer.MarkSubsumedDisjuncts`, which marks a later
  `OR` disjunct dead when its range is a subset of the union of earlier
  disjuncts' ranges on the same column; consumed the same way as the
  contradiction fix above, via `ModuleWalker.IsDeadPredicate`.
- `Verdict.OperandClash` - an oracle-probed type pair that never compiles as
  a comparison at all is a bind-time fact, resolved before the normalize/
  simplify pass this whole audit is about even runs; no runtime predicate
  fold changes whether two types are comparable.
- `Verdict.SeekPreserved` - explicitly excluded from `ScanReportBuilder`'s
  actionable findings; a normalization rescue here has no precision cost
  since nothing is asserted as broken.
- `LEADING_WILDCARD_LIKE` - a literal leading-wildcard pattern has no known
  engine fold: two wildcard `LIKE` patterns on the same column aren't provably
  contradictory from their text alone. Nothing to rescue.
- A `LIKE` predicate whose pattern is a variable or parameter rather than a
  literal used to have a dedicated finding claiming a leading wildcard "can't
  be ruled out statically, forcing a scan." Oracle-confirmed (`SHOWPLAN_XML`
  against a live instance) that this is wrong: a parameterized `LIKE`
  predicate always compiles to an attempted Index Seek with a
  runtime-computed range, even when the actual pattern turns out to have a
  leading wildcard at execution time. The engine never falls back to a scan
  for this shape, so the finding was removed rather than rescued.
- `CARTESIAN_JOIN`'s always-false-inner-join-predicate finding - this rule
  fires *because* it runs the same contradiction detector to prove the `ON`
  predicate unsatisfiable; it is the normalization-aware implementation, not
  a candidate for being rescued by one.
- `CARTESIAN_JOIN`'s join-predicate-empty-with-`WHERE`-clause finding - the
  complementary case: the `ON` predicate alone is satisfiable, but combined
  with the statement's `WHERE` clause the two sides of a direct equi-join
  (`a.Col1 = b.Col2`) are provably constrained to disjoint value sets (e.g.
  `... ON a.X = b.Y WHERE a.X = 5 AND b.Y = 10`). Oracle-confirmed the join
  then returns zero rows unconditionally. Scoped deliberately to a single
  equi-join edge between two named tables with numeric-literal constraints on
  each side; wider generality (string literals, transitive multi-hop join
  chains, composite keys) is real future work, not a rescue candidate for the
  existing shape.
- `CATCH_ALL_PREDICATE`, `CHECK_CONSTRAINT_PREDICATE_CONTRADICTION_INTERVAL`,
  `NOT_NULL_PREDICATE_CONTRADICTION`, `VIEW_CHECK_OPTION_CONTRADICTION`,
  `CHECK_CONSTRAINT_NULL_NOT_HANDLED` - already oracle-confirmed and scoped
  narrowly per the sections above; no additional rescue scenario found.
- `OUTER_JOIN_PREDICATE_COLLAPSE` - documents the engine's own null-rejection
  behavior for a `WHERE`-clause predicate over an outer join's null-supplying
  side; this is what the engine does, not a shape any fold eliminates.
- `SECURITY_PREDICATE_INDEX`, `COMPOSITE_INDEX_LEADING_COLUMN`'s catalog/index
  facts - a Row-Level Security filter predicate's own bound-column-to-index
  relationship and an index's own leading-key-column identity are static
  schema facts independent of any one query's `WHERE`-clause normalization.
- `DuplicationDuplicateSiblingConditionRuleId`,
  `DuplicationNegatedComparisonAsOppositeRuleId`,
  `DuplicationIdenticalBinaryOperandsRuleId` - these reason about procedural
  `IF`/`CASE` control flow, not a boolean expression tree the query
  optimizer's own normalize/simplify pass ever evaluates; the four
  normalization categories in scope for this audit don't apply to them at
  all.

## Built-in function determinism

`ComputedColumnDeterminismChecker` (feeds a computed column's
`IsComputedNonDeterministic` catalog fact, propagated through lineage via
`FromScopeResolver`) walks a computed column's expression for nondeterministic
constructs. A prior consumer, `FullTextIndexDdlScanner`, was removed - its
findings (Msg 7670/7696/9928/column-count-limit on `CREATE`/`ALTER FULLTEXT
INDEX`) can never be observed by this tool's only real entry point
(`scan-db` against an already-deployed database): SQL Server refuses to let
such DDL ever succeed in the first place, so a live catalog can never
contain the broken state the scanner looked for. Microsoft's own
"Deterministic and Nondeterministic Functions"
reference page enumerates the built-in function determinism classification
directly - a genuine closed, documented list, not a free-text source - and is
the right starting point before reaching for the engine's own internal
per-function determinism metadata (unverified at the individual-flag level
and a strictly weaker source than Microsoft's own stated behavior). Every
addition below is still oracle-
confirmed independently (Msg 4936 on a `PERSISTED` computed column, the
cheapest reproduction of the same determinism check `FullTextIndexDdlRuleId`
depends on) rather than taken from the docs page alone, because of one
confirmed discrepancy:

- **`FORMAT`, `PARSENAME`, and `AT TIME ZONE` are oracle-confirmed
  nondeterministic** (Msg 4936 rejects each in a `PERSISTED` computed
  column) and are now covered - `FORMAT`/`PARSENAME` as `FunctionCall`
  names, `AT TIME ZONE` via its own `AtTimeZoneCall` ScriptDom node (not a
  `FunctionCall`). Each is also oracle-confirmed to reach the checker's one
  real consumer: a nonpersisted computed column built from it blocks
  `CREATE FULLTEXT INDEX` with Msg 9928, matching the scanner's own finding.
- **`TEXTPTR` is oracle-confirmed nondeterministic (Msg 4936) but not added
  to the determinism denylist** - a `TEXTPTR`-rooted computed column always
  fails full-text indexing before the engine's own determinism check is
  ever reached (Msg 7670, "not a character-based, XML, image or
  varbinary(max) type column"; the same DDL shape that reaches Msg 9928 for
  `FORMAT`/`PARSENAME`/`AT TIME ZONE` produces Msg 7670 here instead), so
  the determinism entry would be true but dead code through the checker's
  one real caller. The modeling gap this used to depend on is now closed:
  `TEXTPTR` was added to `BuiltinFunctionTypeResolver`'s fixed-return-type
  table (`VARBINARY(16)`, oracle-confirmed via `SQL_VARIANT_PROPERTY`), so
  `ComputedColumnTypeResolver` now infers a `TEXTPTR`-rooted computed
  column's type, and `FullTextIndexDdlScanner`'s `UnsupportedColumnType`
  finding fires on it directly (oracle-confirmed, Msg 7670, tested) - a
  sharper, earlier-catching finding than the determinism check would have
  been anyway.
- **`MIN_ACTIVE_ROWVERSION` is documented as always-nondeterministic but
  oracle-confirmed NOT rejected** in a `PERSISTED` computed column (Docker,
  SQL Server 2025) - the docs page is wrong for this one function. Not
  added; re-confirm oracle-side before ever trusting this specific entry
  from the docs page again.
- **`CHECKSUM(*)` and `NEXT VALUE FOR` can never appear in a computed column
  expression at all** (Msg 1789 and Msg 11719 respectively, unconditional
  parse/bind-time rejections) - neither is reachable through this rule's
  computed-column-expression shape regardless of determinism, so neither
  was added to the checker.
- **Ranking/analytic window functions** (`RANK`, `DENSE_RANK`, `ROW_NUMBER`,
  `NTILE`, `LAG`, `LEAD`, `FIRST_VALUE`, `LAST_VALUE`, `PERCENTILE_CONT`,
  `PERCENTILE_DISC`, `PERCENT_RANK`, `CUME_DIST`) require an `OVER` clause,
  which a computed column expression can never contain (windowed functions
  are restricted to the `SELECT`/`ORDER BY` list) - unreachable here for the
  same reason as `NEXT VALUE FOR`, not oracle-reprobed individually.
- **`GET_TRANSMISSION_STATUS`** (Service Broker, requires a conversation
  handle argument) was not oracle-probed - too narrow a real-world surface
  inside a computed column to be worth the setup cost; left off the
  checker's list pending an actual need.
- **`CAST`/`CONVERT` from a character type to a date/time-family type is
  conditionally nondeterministic, and is now modeled.** A plain `CAST` (no
  style parameter exists) is always nondeterministic. `CONVERT` depends
  entirely on the style code: oracle-swept the full public style-code space
  against a live instance (`CONVERT(..., ..., n)` targeting a date/time
  type) and found the boundary - no style, any style from `0` to `19` or
  from `22` to `100`, and `106, 107, 109, 113` are nondeterministic (Msg
  4936 on `PERSISTED`); `20, 21`, `101`-`105`, `108`, `110`-`112` and the
  styles from `114` up are deterministic. A numeric-source conversion (e.g. `int`→
  `datetime`) is deterministic regardless of style - the rule only applies
  when the source is a character type, matching the well-known reason this
  class of conversion is locale/date-format-dependent. `CHECKSUM`'s
  bare-column-list form (deterministic, oracle-confirmed) was not modeled -
  no consumer needs it and adding an unused fact isn't worth the churn.
- **`CURRENT_TIMESTAMP`, `CURRENT_DATE`, `CURRENT_USER`, `SESSION_USER`,
  `SYSTEM_USER`, and bare `USER` never parse as a `FunctionCall` at all -
  ScriptDom gives them their own dedicated node, `ParameterlessCall`, with a
  closed `ParameterlessCallType` enum covering exactly these six.** The
  checker's prior `CURRENT_TIMESTAMP` entry in the `FunctionCall`-name
  denylist was therefore dead code - that node type is never visited for a
  parameterless keyword call, so the check could never fire. Replaced with
  an `ExplicitVisit(ParameterlessCall)` override that flags the whole node
  type unconditionally; all six enum members are oracle-confirmed
  nondeterministic (Msg 4936, `PERSISTED` computed column), so there is no
  deterministic member to carve out. `CURRENT_DATE` is a SQL Server 2025+
  addition - oracle-confirmed absent on a 2022 engine (Msg 156, "Incorrect
  syntax near the keyword 'CURRENT_DATE'") despite the same ScriptDom
  `TSql160Parser` (2022 grammar) parsing it without error - the grammar
  accepting a keyword is not evidence the connected engine implements it,
  the same lesson `StringSplitArgumentRuleId`'s engine-version gate already
  encodes for a different construct.
- **The engine's own internal builtin-determinism metadata is real and
  directly readable (a fixed-size, per-function descriptor table, one
  determinism bit per entry), but several function names appear more than
  once with conflicting flags** (`year`, `month`, `round`, `concat`,
  `current_time`, and one spatial-method name observed) - multiple internal
  registrations sharing one surface name, not distinct overloads: a
  descriptor field that looked like a possible arity discriminator turned
  out to just be the name's own character length (used by the engine's own
  name-hashing step), identical across every duplicate. The engine's own
  name-lookup structure always favors the most-recently-registered
  descriptor for a given name (newest insertion wins ties) - so for a
  duplicate name, the highest-registration-order entry is the one any real
  by-name call actually resolves to. Deduplicating on that basis reproduced
  every function this project already ships or oracle-confirmed exactly
  (`year`/`month`/`round` deterministic, `format`/`getdate`/`newid`/`rand`
  nondeterministic) and independently reproduced the `MIN_ACTIVE_ROWVERSION`
  docs-page discrepancy above (a single, non-duplicated entry, read as
  deterministic straight from the engine's own metadata) - a second,
  independent confirmation that Microsoft's docs page is wrong for that one
  function, not just a quirk of this project's own oracle probe.

Non-determinism is not only a property of a directly-called function - a
plain column reference inherits it when the column itself is a
non-deterministic computed column (or, transitively, a view column built
on one). The lineage layer's `ColumnProvenance.BaseColumn` now carries this
as a flag sourced from the same computed-column check, and it propagates
through casts, expressions, and set-operation branches the same way type
information already does. No shipped rule currently reads it - it exists so
a future determinism-sensitive rule (e.g. one that needs to know a query
result is non-deterministic because it selects from a non-deterministic
computed/indexed-view column, not because it calls `NEWID()` itself) does
not have to re-derive column ancestry from scratch.

**Full sweep of the internal builtin-determinism metadata (closing the item
above), every surviving delta oracle-confirmed via `PERSISTED` computed
column rejection, not trusted from the internal flag alone.** The raw
internal flag word is not reliable by itself - direct oracle testing found
it flags several genuinely deterministic functions (`ROUND`, `CONCAT`, the
native `MONTH`/`YEAR`/`DAY`, and the `%` modulo operator all compile fine in
a `PERSISTED` computed column despite reading "nondeterministic" in the raw
table; most likely the flag is shared with an unrelated ODBC-canonical
function-escape alias of the same name, not the native T-SQL keyword form).
Every candidate below was independently oracle-confirmed, not taken from the
raw flag - ~80 additional functions added to `ComputedColumnDeterminismChecker`,
grouped by why they're nondeterministic:
- **Catalog/schema metadata** (can change via `ALTER`/`DROP`/rename):
  `OBJECT_ID`, `OBJECT_NAME`, `OBJECTPROPERTY`, `OBJECTPROPERTYEX`, `DB_ID`,
  `DB_NAME`, `DATABASEPROPERTY`, `DATABASEPROPERTYEX`, `SCHEMA_ID`,
  `SCHEMA_NAME`, `COL_NAME`, `COL_LENGTH`, `TYPE_ID`, `TYPE_NAME`,
  `TYPEPROPERTY`, `COLUMNPROPERTY`, `INDEXPROPERTY`, `FILEPROPERTY`,
  `ASSEMBLYPROPERTY`, `COLLATIONPROPERTY`, `CONNECTIONPROPERTY`,
  `SESSIONPROPERTY`, `SERVERPROPERTY`, `INDEX_COL`, `OBJECT_DEFINITION`,
  `OBJECT_SCHEMA_NAME`.
- **Session/connection/environment state:** `APP_NAME`, `HOST_ID`,
  `HOST_NAME`, `PROGRAM_NAME`, `ORIGINAL_LOGIN`, `ORIGINAL_DB_NAME`,
  `CONTEXT_INFO`, `SESSION_CONTEXT`, `CURRENT_TRANSACTION_ID`, `XACT_STATE`,
  `CURRENT_TIMEZONE`, `CURRENT_TIMEZONE_ID`, `CURRENT_REQUEST_ID`,
  `DATABASE_PRINCIPAL_ID`, `DEFAULT_DOMAIN`, `LOGINPROPERTY`.
- **Permission/identity checks** (can change independent of the row):
  `USER_ID`, `USER_NAME`, `SUSER_ID`, `SUSER_NAME`, `SUSER_SID`,
  `SUSER_SNAME`, `IS_MEMBER`, `IS_ROLEMEMBER`, `IS_SRVROLEMEMBER`,
  `HAS_PERMS_BY_NAME`, `HAS_DBACCESS`, `PERMISSIONS`.
- **Identity/sequence/counter state:** `IDENT_CURRENT`, `IDENT_INCR`,
  `IDENT_SEED`, `SCOPE_IDENTITY`, `ROWCOUNT_BIG`, `GETANSINULL`,
  `STATS_DATE`, `CHANGE_TRACKING_CURRENT_VERSION`,
  `CHANGE_TRACKING_MIN_VALID_VERSION`.
- **Locking/lock-state:** `APPLOCK_MODE`, `APPLOCK_TEST`.
- **Cryptography** (random IV/salt per call, or key-material state that can
  change): `COMPRESS`, `PWDENCRYPT`, `PWDCOMPARE`, `KEY_GUID`,
  `KEY_ID`, `KEY_NAME`, `CERTPROPERTY`, `ASYMKEY_ID`, `ASYMKEYPROPERTY`,
  `SYMKEYPROPERTY`, `SIGNBYASYMKEY`.
- **Culture/locale-dependent formatting** (the same class of hazard as the
  `CAST`/`CONVERT` style-dependence above, confirmed unconditional
  regardless of the datepart argument): `DATENAME`, `FORMATMESSAGE`.
- **SQL Server 2025 vector functions** (floating-point vector-similarity
  math; a real, previously-undocumented-anywhere finding - a fixed-input
  `VECTOR_DISTANCE`/`VECTOR_NORM`/`VECTOR_NORMALIZE` call still compiles fine
  as a plain `CAST(... AS VECTOR(n))` computed column, ruling out the
  `VECTOR` type itself as the cause): `VECTOR_DISTANCE`, `VECTOR_NORM`,
  `VECTOR_NORMALIZE`, `VECTORPROPERTY`.
- **`PARSE`/`TRY_PARSE`** - dedicated `ParseCall`/`TryParseCall` ScriptDom
  node types, not generic `FunctionCall`, so they needed their own visitor
  overrides, not a denylist entry; culture-dependent parsing, the same
  underlying hazard class as `CONVERT`'s style-dependence.
- **`TRY_CAST`/`TRY_CONVERT` char-to-date-family conversion** - a real,
  previously-missed gap: the existing `CAST`/`CONVERT` style-dependent
  date-conversion rule was never wired to the `TRY_` variants, which are
  separate ScriptDom node types (`TryCastCall`/`TryConvertCall`) and follow
  the identical style-code rule (oracle-confirmed: `TRY_CAST(varchar AS
  date)` and `TRY_CONVERT(date, varchar, 9)` both reject; `TRY_CONVERT(date,
  varchar, 112)` doesn't).
- **Explicitly checked and excluded, not silently skipped:** `BIT_LENGTH`
  and `OCTET_LENGTH` don't exist as callable functions in this engine
  version despite appearing in the internal metadata table (likely
  reserved/unimplemented ANSI-standard names); `JSON_ARRAYAGG`/
  `JSON_OBJECTAGG` are aggregates and the engine rejects any aggregate in a
  computed column expression outright (Msg 175), so their determinism is
  structurally unreachable, matching the existing ranking/window-function
  exclusion above.

`AI_GENERATE_EMBEDDINGS` is now added and oracle-confirmed - the initial
"couldn't be oracle-confirmed without a configured external model endpoint"
assumption was wrong: the determinism check happens at bind time, before
any real network call, so a throwaway `CREATE EXTERNAL MODEL` object
pointing at a nonexistent endpoint was enough (Msg 4936 fires regardless of
whether the model reference itself resolves). It's a dedicated
`AIGenerateEmbeddingsFunctionCall` ScriptDom node (its `USE MODEL` clause
isn't a normal argument list), not a generic `FunctionCall`, so it needed
its own visitor override rather than a denylist string entry - the same
class of gap `PARSE`/`TRY_PARSE` needed. The other SQL Server 2025 `AI_*`
functions (`AI_GENERATE_RESPONSE`, `AI_SUMMARIZE`, `AI_CLASSIFY`,
`AI_ANALYZE_SENTIMENT`, `AI_EXTRACT`, `AI_FIX_GRAMMAR`, `AI_TRANSLATE`) are
not recognized by this specific engine build at all (`'AI_GENERATE_RESPONSE'
is not a recognized built-in function name`, even though ScriptDom itself
already has a dedicated `AIGenerateResponseFunctionCall` node type for it) -
a parser/engine version mismatch, not a real-vs-fake question; left out
until a build that actually implements them is available to confirm
against, not added on inference alone.

## Halloween Protection bypasses for self-referencing DML

`SelfReferencingDmlRuleId`'s scanner excludes any INSERT/UPDATE/DELETE/MERGE
whose own TOP row limiter is the literal integer 1 (not `PERCENT`, not a
variable/parameter): oracle-confirmed, via compile-only `SET SHOWPLAN_XML`
probes across all four statement kinds and cross-checked against otherwise-
identical TOP(2)/TOP(1) PERCENT controls, that a literal TOP(1) drops the
Eager Spool/Sort entirely - the guaranteed-at-most-one-row cardinality alone
satisfies Halloween Protection.

A second bypass exists in the engine (an internal nest-ID-based tracking mode
that can skip the spool independent of TOP), but its real gating conditions
are execution-context internals - not a simple compatibility-level or catalog
property check - and empirical probes against ordinary top-level self-
referencing DML on a plain disk-based, non-FILESTREAM, non-replicated table
never triggered it: the Eager Spool/Sort still appeared in every case tried
outside the literal-TOP(1) shape above. Not implemented - no catalog-decidable
condition for it was found precise enough to gate on.

## Write-loss at MERGE insert sites

`MERGE ... WHEN NOT MATCHED THEN INSERT (cols) VALUES (...)` converts each value to the target column's
type with the same silent cut as `INSERT ... VALUES`: on SQL Server 2022 and 2025 a `DECIMAL(10,5)` value
`1.23456` stored in `DECIMAL(10,2)` becomes `1.23`, an `NVARCHAR` value with a non-ASCII character stored in
`VARCHAR` becomes `?`, and a `DATETIME2(7)` time `10:00:00.9999999` stored in `DATETIME2(0)` becomes
`10:00:01`. The write-loss analysis now covers these sites, including an insert action with no column
list (values pair with the target columns in order, skipping identity and computed columns). Fitting values
and over-long strings (error 2628) are not part of the claim. `OUTPUT inserted.col INTO target (col)`
(and `deleted.col`) converts the same way and is analyzed for a plain pseudo-table column. A column `DEFAULT`
constant is cut the same way on both servers (`DEFAULT 1.23456` on `DECIMAL(5,2)` stores `1.23`), but it is
not analyzed: a default has no statement site in a live catalog scan, so such a finding would never reach
`scan-db`.

## INSERT TOP with a SELECT that has an ORDER BY

`INSERT TOP (3) INTO d SELECT a FROM s ORDER BY a DESC` puts the `TOP` on the insert. On SQL Server 2022
and 2025 it inserted 1, 2, 3 from a 200-row source, where `INSERT INTO d SELECT TOP (3) a ... ORDER BY a
DESC` inserted 200, 199, 198. The rule reports a non-percent `TOP` on an `INSERT ... SELECT` whose single
query has an `ORDER BY` and no `TOP` of its own. Without an `ORDER BY` the existing bare-TOP reasoning
would apply and is not part of this rule; the engine can coincide with the ordered result for some
sources, which the paired test avoids by using a descending order.

## LIKE against a DATETIME or SMALLDATETIME column with a digit-leading pattern

`LIKE` converts a non-text left operand to text first. On SQL Server 2022 and 2025 a `DATETIME` or
`SMALLDATETIME` becomes `Jan  5 2024 10:30AM`, which starts with a month name: `dt LIKE '2024-01%'`,
`'2024%'`, `'5%'` and `'[0-9]%'` match nothing for a January row, while `'Jan%'` and `'%2024%'` match and
`dt NOT LIKE '2024-01%'` returns the row. `DATE`, `DATETIME2`, `FLOAT` and `MONEY` operands convert to
digit-leading text and match. The rule reports a `DATETIME`/`SMALLDATETIME` column compared with a string
literal pattern whose first character is a digit; bracket sets, leading wildcards and variable patterns
are not reported, and neither are `FLOAT`, `REAL` or money columns.

## Decimal scale cut by addition and subtraction

Adding or subtracting two decimal operands needs `max(s1, s2) + max(p1 - s1, p2 - s2) + 1` digits. When
that exceeds 38 the engine keeps the integer digits and reduces the scale (SQL Server 2022 and 2025:
`DECLARE @a DECIMAL(38,10) = 1.0000000001, @b DECIMAL(38,2) = 1.01; SELECT @a + @b` returns six
decimal places, and `18,10` plus `18,2` keeps ten). The rule covers `+` and `-` between two declared
operands (columns, variables, `CAST`/`CONVERT`) the same way it covers `*` and `/`; operands of the same
scale keep it. `SUM`/`AVG` operands (always precision 38) are not covered, because the paired verifier
narrows declared types and a `SUM` has none to narrow.

## A bare column in a subquery that binds to the enclosing query

On SQL Server 2022 and 2025 an unqualified column in the select list of an `IN`, `NOT IN` or `= ANY`
subquery that none of the subquery's FROM sources has binds to the enclosing query instead of raising
error 207: with three parent rows and a child table without an `Id` column, `Id IN (SELECT Id FROM
child)` returns all three rows and `Id NOT IN (SELECT Id FROM child)` returns none, while `SELECT K FROM
child` gives the one real match. `EXISTS (SELECT 1 FROM child WHERE K = p.Id)` is the legal correlated
form. The rule reports only a single bare column in the select list when every FROM source of the
subquery has a known column list and none has that column; a subquery without a FROM clause, a qualified
column, or a source whose columns are unknown is not reported. `UPDATE SET`, `DELETE` predicates, `MERGE`
and `APPLY` forms are not part of the rule.

The same lookup order makes a bare name that the subquery's own source also has bind to that source,
so `EXISTS (SELECT 1 FROM child AS c WHERE c.Id = Id)` compares `c.Id` with itself. On SQL Server 2022
and 2025 with four parent rows and two child rows it returns all four parent rows (`c.Id = o.Id` returns
two), `NOT EXISTS` returns none, a scalar `MAX` subquery and a `CROSS APPLY (SELECT TOP (1) ...)` return
the same value for every row, `UPDATE ... SET v = (SELECT w ... WHERE c.id = id)` assigns to every row,
a `DELETE` with the `EXISTS` removes every row, and `<>` or `<` is never true. The rule reports a
comparison (`=`, `<>`, `!=`, `<`, `>`, `<=`, `>=`) inside a subquery in which one operand is qualified
with an alias or table name of the subquery's FROM clause, the other operand is the same column name
unqualified and resolves to exactly that source, and an enclosing scope exposes a column of that name
through exactly one source (so the intended correlation can be written). Two bare names, a bare name that
the subquery's sources do not have, an enclosing column that is already qualified (`o.Id = Id` is the
correct idiom) and comparisons outside a subquery are not reported.

## ORDER BY on a name that is also the alias of a converted column

A bare name in `ORDER BY` is matched against the names of the select list first (the database's
default collation decides equality) and against the `FROM` columns only when no select item has that
name; a qualified name, an expression such as `d + 0` or `CAST(d AS date)`, and the `ORDER BY` inside
`OVER` or `WITHIN GROUP` always bind to the source column, and two select items with that name raise
error 209. On SQL Server 2022 and 2025, `SELECT CONVERT(varchar(10), d, 103) AS d FROM t ORDER BY d`
sorts `01/02/2024, 05/01/2024, 15/01/2024, 31/12/2023`, while `ORDER BY t.d` gives the date order, and
`TOP` and `OFFSET ... FETCH` then return different rows. The text of a style sorts like the date only
for the year-first fixed-width styles: comparing the text order with the date order over 400 dates under
`Latin1_General_CI_AS` and `Latin1_General_BIN2` on both servers gives the sorting styles 20, 21, 23, 25,
102, 111, 112, 120, 121, 126 and 127 for every date-bearing type (the same list without 23, 102, 111 and
112, plus 8, 13, 24, 108, 113 and 114, for `TIME`), and the text of every other style differs from the date
order at least once in that sample: 0, 1 to 7, 9 to 13, 22, 100, 101, 103 to 107, 109, 110, 113, 130 and 131
for the date-bearing types, and 0, 9, 22, 100, 109, 130 and 131 for `TIME`. Without a style, `CAST` and `CONVERT` of a `DATETIME` or `SMALLDATETIME` give `Jan  5 2024
10:30AM`, while `DATE`, `DATETIME2`, `DATETIMEOFFSET` and `TIME` give the year-first form. The rule reports a bare `ORDER BY` name that equals the alias
of a `CAST`, `CONVERT` or `FORMAT` (a pattern that starts with `d` or `M` and holds `yyyy` later, and no
quoted or escaped text) to character text of the column of the same name, when the column is a date or
time type and the format does not sort like the date. Not reported: the two-digit-year styles 2, 11 and
12 (they sort within one century), the time-only styles of `DATETIME` (8, 24, 108, 114), an alias with
another name, numeric columns (`CAST(n AS varchar)` sorts like the number when every value has the same
width, which a schema cannot show), `DISTINCT` and `GROUP BY` queries (a qualified name is not allowed
there), `UNION` queries and variable styles.

## AVG of an integer type converted to a type with a fraction

On SQL Server 2022 and 2025 `AVG` over `TINYINT` or `SMALLINT` returns `INT`, over `INT` returns `INT` and
over `BIGINT` returns `BIGINT` (`SQL_VARIANT_PROPERTY` of the result), and the truncation happens inside the
aggregate: for the values 1, 2 and 2, `AVG` is 1, `CAST(AVG(i) AS DECIMAL(10, 2))` is 1.00, `CAST(AVG(i) AS FLOAT)`
is 1 and `CONVERT(MONEY, AVG(i))` is 1.0000, while `AVG(CAST(i AS DECIMAL(38, 6)))` is 1.666666 (the same with
`DISTINCT` and with `OVER`). `AVG` of `DECIMAL`, `FLOAT` and of an integer multiplied by `1.0` keeps the
fraction. The rule reports only a `CAST` or `CONVERT` that wraps the `AVG` call directly and converts to `DECIMAL`
or `NUMERIC` with a scale above zero, `FLOAT`, `REAL`, `MONEY` or `SMALLMONEY`: that conversion shows the
author expected a fraction. An integer average that is not converted (an integer average can be intended),
a conversion to an integer type or to a scale of zero (the engine rounds the decimal average where the integer
average was truncated, but the whole number is what the author asked for), and text targets are not reported.

## Integer division converted to a type with a fraction

Dividing two integer-typed operands is an integer division on SQL Server 2022 and 2025 (`int / int` is `int`,
`bigint / int` is `bigint`, `tinyint / tinyint` is `tinyint`): with the rows (7, 2) and (1, 3), `CAST(a / b AS
DECIMAL(9, 2))` is 3.00 and 0.00, `CAST(a / b * 100.0 AS DECIMAL(9, 2))` is 300.00 and 0.00, `CAST(1.0 * (a / b) AS
DECIMAL(9, 2))` is 3.00 and 0.00, while `CAST(a * 1.0 / b AS DECIMAL(9, 2))` and `CAST(100.0 * a / b ...)` keep the fraction
(3.50, 0.33) because their dividend is already decimal; a decimal or float operand, and `CAST(a % b ...)`,
are unaffected. The rule reports a `CAST` or `CONVERT` to `DECIMAL`/`NUMERIC` with a scale above zero, `FLOAT`, `REAL`,
`MONEY` or `SMALLMONEY` whose operand reaches a division of two integer-typed operands through `+`, `-`, `*`, `/`,
unary signs and parentheses only. Not reported: a division of two literals, a division under a function call or
`CASE`, a conversion to an integer type, to a scale of zero (the engine then rounds the decimal quotient where
the integer quotient was truncated, but a whole number is what was asked for), to text, and a division that is
not converted at all (the integer quotient may be intended).

## Reading @@ROWCOUNT and @@ERROR after another statement

`@@ROWCOUNT` and `@@ERROR` describe only the statement that ran last. On SQL Server 2022 and 2025,
after an `UPDATE` of three rows (or an `INSERT` that fails with error 515) a following `SET NOCOUNT ON`
or other `SET` option, `PRINT`, `WAITFOR`, `RAISERROR` with severity 10, `BEGIN`/`COMMIT TRANSACTION`
leaves `@@ROWCOUNT` at 0 and `@@ERROR` at 0; `SET @v = ...`, `DECLARE @v INT = ...` and a statement that
itself reads `@@ROWCOUNT` leave `@@ROWCOUNT` at 1 and `@@ERROR` at 0. A `DECLARE` without an initializer
keeps both. `IF`, `WHILE` and `TRY` return the value of the statement they ran inside, `EXEC` leaves
the callee's value, and a label can be reached by a jump, so none of those is treated as a reset. The
rule reports a read of `@@ROWCOUNT` or `@@ERROR` in a statement list when the statements right before it,
skipping `DECLARE` without an initializer, are resetting statements that follow an `INSERT`, `UPDATE`,
`DELETE` or `MERGE`; a read in the same statement list directly after the DML, after anything else, or at
the start of a list is not reported.

## Variable assignment by SELECT

A `SELECT @v = expr` assigns on every execution only when it always produces a row. On SQL Server
2022 and 2025 the variable keeps its earlier value for `SELECT @v = 1 WHERE <condition that is false>`,
`SELECT @v = COUNT(*) FROM t HAVING COUNT(*) > 5` and `SELECT TOP 0 @v = ...`, so the assignment
is conditional for the unassigned-output-parameter rule. An ungrouped aggregate with no `HAVING`
and no `TOP 0` still assigns even when its `WHERE` removes every row (`SELECT @c = COUNT(*) FROM t
WHERE 1 = 0` and `SELECT @c = COUNT(*) WHERE 1 = 0` both assign 0), a FROM-less select with no
`WHERE` or a `WHERE` that compares two integer literals as true assigns, and `TOP 1` assigns.

## OR across different columns of one table with an outer reference

`t.a = o.x OR t.b = o.y`, with `a` and `b` each leading an index on `t` and `o` another table, is not
planned as one index seek per arm. On SQL Server 2022 and 2025 at compatibility levels 130 through 170 the
plan is a scan of the other table, a Table Spool and a Clustered Index Scan of `t` with the whole OR as a
predicate, whether the OR is a top-level conjunct of an inner or left join's `ON`, of the `WHERE` of a
plain `CROSS APPLY` subquery, or of the `WHERE` of a plain correlated `EXISTS` subquery. It stays a scan
with an extra `AND` on an unindexed column of `t`, with a constant or variable arm beside a correlated
one, with three arms, and with range, `BETWEEN` and `IN` arms; an unindexed arm column or an arm that
converts its column cannot seek either way. The same OR seeks (an index union of one seek per arm) when
every arm tests the same column or is an `IN` list, when no arm reads another table, under `NOT EXISTS`,
as `EXISTS (...) OR EXISTS (...)`, inside `OUTER APPLY`, when the `CROSS APPLY` subquery has `TOP`, an
aggregate or an `ORDER BY`, as a `UNION` of one join per arm, and with `FORCESEEK` on `t`, either inline or
as `OPTION (TABLE HINT(t, FORCESEEK))`. When another conjunct seeks a leading key of `t` (`t.id = o.id AND
(...)`) the OR is only a residual on that seek. `FORCESEEK` on an arm column without an index, on a column
compared with a conversion, or on the preserved side of an outer join fails with error 8622, which is how
the paired oracle refutes those silent cases.

The rule reports the `OR` once, on the first table among the join operands (or the single table of the
subquery) whose arms are all single comparisons of a bare column with `=`, `<`, `>`, `<=`, `>=`, `BETWEEN`
or `IN`, at least two distinct columns, every column the leading key of an enabled unfiltered index, every
comparison free of a conversion of the column, and at least one comparison reading another table. It is
silent for the preserved side of an outer join and for `FULL JOIN`, for `OUTER APPLY`, for `NOT EXISTS`, for
a subquery that is not a plain single-table select (`TOP`, `DISTINCT`, aggregates, `ORDER BY`, more than
one table), for an `EXISTS` that is not itself a top-level conjunct, for a table carrying `FORCESEEK`,
`FORCESCAN` or an `INDEX` hint or named in an `OPTION (TABLE HINT ...)`, and for a view, derived table,
CTE, temporary table or memory-optimized table in place of the base table. Any other conjunct of the
same condition (or, for a join, of the whole query) that touches a leading index key of the table or joins
it to another source with a comparison silences it as well.

Every arm comparing with the same indexed column of the other table (`o.x = a.id OR o.y = a.id` with
`a.id` a key) is also silent. The engine can then read `o` once and seek `a` for each row, and which of the
two plans it picks depends on the row counts: with a 100-row `a` and a 20000-row `o` the plan was the spool
and scan above, and with both at 20000 rows it was a seek on `a.id`. Whether the other table can take the
seek is not known from the text alone, so the rule leaves the shape unreported. A scan can also be the
cheaper plan for a small table, so the finding states what the plan does and not that it is slow.

## Variable filter on a window PARTITION BY column below compatibility level 160

A derived table or CTE that computes window functions, filtered in the outer query on a column every
window function partitions by, can have the filter applied before the window function, so the index on
the column is seeked and only one group is numbered. On SQL Server 2022 and 2025 below compatibility
level 160 that happens for a literal but not for a variable or a procedure parameter: the plan reads the
table without a seek on the column and filters after the window function. `OPTION (RECOMPILE)`, which
embeds the value, `USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_160')` and a database at level 160 or
higher all restore the seek in the actual plan. A window function whose output the outer query never reads is
dropped by the optimizer and does not block the seek; one that the outer query reads and that partitions
by another column, or by nothing, does. The rule reports an equality of an outer column with a variable
or parameter of the same type category, against a single-table derived table or CTE with no `TOP`,
`DISTINCT` or `GROUP BY`, when the partition column leads an enabled unfiltered index, the level is known
and below 160 (the hint overrides the database level in both directions), and the statement has no
`OPTION (TABLE HINT ...)`. A `CROSS JOIN` to a derived table of constants only (one row, no `FROM` or
`WHERE`) beside the derived table, the CTE or the table inside it changes neither the plan nor the finding.
Other comparison operators, views and several real tables are not reported.

## Index hints and table hints that decide whether a seek is possible

`WITH (INDEX(name))` on a table can seek only through that index, so the predicate column is reachable
only when the named index is enabled, unfiltered, rowstore and leads with the column; a disabled index
raises error 315 and is not treated as seekable. `FORCESEEK` leaves every index reachable and
`FORCESCAN` removes the seek. `INDEX(0)` alone removes the seek, `INDEX(1)` reaches only the clustered
index, several `INDEX` hints on one table reach no named index, `FORCESEEK(index(cols))` restricts the
seek to the named index like `INDEX(name)`, and `NOEXPAND` on a view removes the seek on the view's
columns. `OPTION (TABLE HINT(obj, ...))` applies only to the table reference it
names, not to the whole statement. `LEFT(s, n)` and `RIGHT(s, n)` around an indexed column prevent the
seek like any other function, and a `LEFT(s, n)` with a literal `n` is advised as a `LIKE` prefix only
for `LEFT`; `RIGHT` has no prefix form.

## Memory-optimized (Hekaton) table structural restrictions

Oracle-confirmed directly (Docker, SQL Server 2022/2025) against a real
`WITH (MEMORY_OPTIMIZED = ON)` table: a rowstore CLUSTERED index (including
the bare-`PRIMARY KEY` default), INCLUDE columns on any index, a filtered
(`WHERE`) index, a foreign key crossing memory-optimized/disk-based storage
in either direction, a non-`NO ACTION` referential action between two
memory-optimized tables, an unsupported column type (`xml`/`json`/
`sql_variant`/`text`/`ntext`/`image`/`timestamp`/`rowversion`/`hierarchyid`/
`geometry`/`geography`), a `char`/`varchar` column with a UTF-8 collation,
and `LEDGER = ON` combined with `MEMORY_OPTIMIZED = ON` all fail with a
hard, synchronous DDL error (Msg 12317/10664/10794/10778/12356/12359
respectively) - every one of these confirmed atomic for every DDL path that
could produce it, not just the `CREATE TABLE` form that first surfaced it:
an `ALTER TABLE ADD`/`ALTER COLUMN`, an `ALTER TABLE ADD INDEX`/`ADD
CONSTRAINT`, and widening a column already covered by an index (blocked by
the index's own column dependency) all fail the same way. No CREATE/ALTER
path leaves the rejected state reachable in a live catalog, so `scan-db`
(which reads only an already-deployed catalog) could never see it - out of
scope per the hard-error DDL/DML rule in `CLAUDE.md`; no rule scanners are
shipped for any of these. `VARCHAR(MAX)`/`NVARCHAR(MAX)`/`VARBINARY(MAX)`, a
`PERSISTED` computed column, and a custom `IDENTITY` seed/increment other
than `(1,1)` (Msg 12339) are all legal on a memory-optimized table and must
not be flagged if a future rule ever touches this area again.

There is no fixed byte-size ceiling enforced on a memory-optimized table's
row at CREATE TABLE or INSERT time on SQL Server 2022 - directly probed
with three `CHAR(8000)` columns (24,000+ fixed bytes) both deploying and
accepting an INSERT with no error. The commonly cited 8,060-byte in-row
limit for memory-optimized tables does not hold on a current engine; do not
implement a rule for it.

## Natively compiled T-SQL module restrictions

A `CREATE`/`ALTER ... WITH NATIVE_COMPILATION` module that calls an
unsupported built-in, carries an unsupported query hint, references a CLR
UDT, uses `ERROR_*` outside a `CATCH` block, or calls a non-natively-compiled
routine always fails to compile (a hard, synchronous Msg 10794/10792/12342/
12344 at `CREATE`/`ALTER` time) - oracle-confirmed directly (Docker, SQL
Server 2022/2025) across all five shapes. A rule family for these was
shipped and then removed: `scan-db` reads only an already-deployed catalog
from `sys.*`, and a module that fails to compile can never exist there to be
scanned, the same reachability gap that killed `FullTextIndexDdlScanner`
(see CLAUDE.md's "Hard-error DDL/DML is out of scope"). Do not re-propose a
rule for any of these shapes.

- **`GENERATED ALWAYS AS ROW START/END` (temporal) on a memory-optimized
  table deploys cleanly** - oracle-tested; not the restriction the original
  task item loosely gestured at. The `LEDGER`/`MEMORY_OPTIMIZED` conflict
  (shipped, catalog-observable) is the closest confirmed fact found in this
  area.

## Key columns after a seek ends: later predicates become residual

An index seek takes predicates on the key columns in key order and stops at the first column that cannot
extend it; predicates on the key columns after that point show up as a `Predicate` (residual) on the seek
operator instead of in `SeekPredicates`. Executed plans on SQL Server 2022 and 2025 give these shapes, each
checked with `SELECT Id` (the clustering key) against a table with a 60,000-row spread of values:

* An equality on one value, or a one-value `IN`, extends the seek and leaves the sort
  direction the next column is compared with unchanged. A list of several distinct values (`IN`, or an
  `OR` of equalities on one column) extends the seek too, and from then on the next key column must be
  stored in the same direction as the last list column or the seek stops before it: `(A ASC, B DESC)` with
  `A IN (1, 2) AND B > 5` or `B = 5` seeks `A` and leaves `B` residual, while `A = 1 AND B > 5`, `A IN (1, 1)
  AND B > 5`, `A IN (1) AND B > 5`, all-ascending and all-descending keys seek both columns. An equality
  between two lists does not change the direction compared against: `(A ASC, B ASC, C DESC)` with
  `A IN (1, 2) AND B = 5 AND C = 7` seeks `A` and `B` and leaves `C` residual, and `(A ASC, B DESC, C ASC)`
  with `A = 1 AND B IN (5, 6) AND C = 7` seeks `A` and `B` and leaves `C` residual.
* A range (`<`, `<=`, `>`, `>=`, `BETWEEN`) on a key column ends the seek: later columns matched by an
  equality or a list are residual, whether or not a column between them has a predicate. `A > 90 AND B = 5`
  seeks `A` and leaves `B` residual; with both bounds (`BETWEEN`) the plan also uses `B` in the seek
  boundaries but keeps it residual. Variables behave like literals.
* Duplicates in a list of literals are removed before the shape is decided; a list of variables keeps
  its length even when the values will be equal.
* Lists that multiply to more than 64 combinations end the seek at the column that would overflow: nine
  values on `A` and eight on `B` seek `A` and leave `B` and `C` residual, eight and eight seek all three.
  The rule does not report this: the engine reads fewer seek operations for more rows and there is no key
  order or direction that avoids it for the same lists.

The rule `later-key-predicates-residual` reports the first two shapes when the index holds every column the
statement reads and no other index on the table seeks as many key columns, and it stays silent when the
table is partitioned, memory-optimized, carries a columnstore index, is hinted, joined to itself, or when a
unique index is matched on every key column. A key column with no predicate between the seek and a later
predicate (`A = 1 AND C = 5` on `(A, B, C)`) is not reported unless a range precedes it. The paired verifier
creates an index with the key order or directions that remove the cause and checks that the later column
turns into a seek predicate.

## Partition elimination lost to a wrapped partitioning column

The engine narrows the partitions of a partitioned table from the comparison of the bare partitioning
column with a value or range (equality, `<`, `<=`, `>`, `>=`, `BETWEEN`, `IN`); `<>` never narrows. On SQL
Server 2022 and 2025 the executed plan showed one partition accessed for `K = 15` and `K = @p`, and every
partition accessed for `K + 0 = 15`, `ABS(K) = 15`, `K * 1 BETWEEN ...`, `YEAR(D) = 2020`,
`DATEADD(DAY, 1, D) >= ...`, `CAST(K AS VARCHAR(10)) = '15'`, `CAST(K AS BIGINT) = 15` and
`CAST(D AS DATE) = ...`, so even a conversion the engine seeks through reads every partition. `ISNULL(K, 0)`
on a NOT NULL column is simplified away and still narrows. A bare comparison beside the wrapped one keeps
the narrowing. At a boundary constant the bare form can read one partition fewer under RANGE RIGHT for
`<` and not under RANGE LEFT for `>` (`K > 10` read three partitions under RIGHT and four under LEFT).
The rule reports a wrapper over the partitioning column of a table whose indexes are all aligned with its
scheme, in a top-level `=`, range, `BETWEEN` or `IN` comparison with a column-free other side, when no other
predicate of the statement mentions that column name.

The engine builds the narrowing predicate from a comparison only when one side is the bare column
identifier, the comparison is `=`, `<`, `<=`, `>`, `>=` or IS, and the other side does not mention the
column; an `OR` narrows only when every branch yields such a predicate. The side that converts in a
comparison is the one with the lower type precedence (strings, binaries and the narrow or wide string pair
tie within their family), so a variable, parameter or CAST of a higher-precedence type leaves the column
under a conversion and nothing narrows (`INT` column against a `BIGINT`, `DECIMAL` or `FLOAT` variable,
`DATETIME` against `DATETIME2`, `DATE` against `DATETIME`). The rule reports that conversion for a
variable, parameter or CAST operand; a literal operand is not reported because its type depends on how
the statement is parameterized, and neither is a statement with `OPTION (RECOMPILE)`, which also reads every partition but is left unreported
to stay precise. It also reports a wrapper inside an `OR` whose branches all compare that column, when the wrapped
branches share one text so a single rewrite narrows the partitions. Not reported: `<>`, negation, an `OR`
with a branch on another column or with differently wrapped branches, a comparison with another column,
hinted tables, and a conversion inside `BETWEEN` or an `IN` list.

## Partitioned view member elimination lost to a wrapped view column

A view that is a `UNION ALL` of member tables is narrowed the same way a partitioned table is, through the
member CHECK constraints: the select is pushed into every member, a bare column compared with a value that
contradicts a member's trusted CHECK constraint removes the member from the plan, and a bare column
compared with a variable keeps the member behind a startup filter that the executor evaluates before the
member runs (a startup expression of at most 48 nodes is built from the constrained columns of the member).
A wrapped view column gives the engine no interval to compare with the constraint, so every member is
read. The rule reports a wrapper over a view column in a top-level `=`, range, `BETWEEN` or `IN`
comparison with an integer literal or variable operands, when the view is a `UNION ALL` of single-table
selects that name the column, every member is a rowstore base table, at least one member has a trusted
CHECK constraint on the column that the bare literal comparison would contradict (or, for variables, any
such constraint), and no other predicate mentions the column name. Not reported: `UNION` without `ALL`,
`SELECT *` members, members with joins, grouping or TOP, an `OR`, a view without any member constraint,
and a bare comparison that no member constraint contradicts.

## Joins without an equality key are not reported

The engine can run a join as a hash or merge join only when `CPredUtil::ExtractComparisonKeys` finds a
top-level `=` (or `IS`) conjunct whose two sides each depend on one join input; with none,
`FIsOnlyLoopJoinViable` leaves nested loops as the only algorithm. An `ON` clause such as
`a.x = b.x OR a.x IS NULL OR b.x IS NULL` has no such key (`FHasOpNotInPattern` recognises that shape only
for the null-aware NOT IN anti semi join). Whether nested loops over such a join is harmful depends on the
row counts of the two inputs and on whether the inner side is seekable for the inequality, neither of
which is decidable from the SQL text and the schema, so no rule reports it. The index-lookup rules for
inner, left outer, semi, anti semi and pseudo-select joins share one body, which agrees with the
preserved-side silence of the OR-across-columns rule.

## Settled (do not re-propose)

* **`sp_execute_external_script`'s `WITH RESULT SETS` column declaration
  (reused name / missing type / rejected type) - killed, not statically
  decidable.** The item assumed SQL Server rejects a duplicate column name,
  an untyped column, or specific "rejected" data types when the clause
  redefines this procedure's output shape. Oracle-checked (Docker, SQL
  Server 2025): a plain `EXEC <proc> WITH RESULT SETS ((x INT, x
  VARCHAR(10)))` against an ordinary procedure is accepted with no error -
  duplicate names are not rejected by the engine. An untyped column
  (`WITH RESULT SETS ((x))`) is a ScriptDom parse error already, not a
  distinguishable AST shape to flag. The documented "unsupported data
  types" list for `sp_execute_external_script`
  (`cursor`/`timestamp`/`datetime2`/`datetimeoffset`/`time`/`sql_variant`/
  `text`/`image`/`xml`/`hierarchyid`/`geometry`/`geography`/CLR UDTs)
  governs the *input* query and `@params`, not the `WITH RESULT SETS`
  output column list - Microsoft's own docs make that scope explicit.
  Whether the engine actually rejects any of those types when declared as
  *output* columns can only be observed by running a real R/Python script
  through Machine Learning Services and inspecting the result, which is
  unavailable in this environment (no ML Services runtime, EULA
  unaccepted) and, more fundamentally, not something SQL Server's own
  catalog/metadata can describe ahead of time - the procedure's actual
  output shape depends on arbitrary external-script logic, unlike a
  T-SQL procedure's `DESCRIBE FIRST RESULT SET`-able shape. Out of scope
  under the decidable-from-catalog-data rule; `ExecResultSetsShapeCandidateScanner`
  already covers `WITH RESULT SETS` shape/type mismatches for ordinary
  T-SQL procedures via live `DESCRIBE`, which is the part of this space
  that is decidable.

* **`JsonIndexRewriteEligibleRuleId` shipped, then removed.** The rule fired on
  `JSON_VALUE(column, path) = value` and recommended rewriting to
  `JSON_CONTAINS(column, value, path) = 1` on the claim that the rewrite makes
  the predicate seek a JSON index. Oracle-confirmed (SQL Server 2025) that
  `JSON_CONTAINS(...) = 1` only seeks a JSON index when `path` targets an array
  (membership check) — never for a scalar property path such as `$.status`.
  `JSON_VALUE` returns `NULL` for any path targeting an array or object, so the
  predicate shape the rule detects can, by construction, only ever be the scalar
  case — the one case where the recommended rewrite does not work. No reachable
  noncompliant example has a working fix, so the rule was removed rather than
  narrowed.

* **`OPENJSON WITH` schema projecting a native `json`-typed column while an
  "enabling feature switch" is off - killed, no such switch exists.** The item
  assumed native `json`-type support in `OPENJSON`'s `WITH` clause is gated by
  some server/database configuration that could be off, making the projection
  silently misbehave. Oracle-checked (Docker, SQL Server 2025, RTM CU8,
  compatibility level 170 and 160 both tried): `sys.database_scoped_configurations`
  has no `PREVIEW_FEATURES` row or any other JSON-named entry on this build, and
  `sp_configure` has no JSON-related option either - the native `json` type and
  `OPENJSON ... WITH (col json '$.path' AS JSON)` both work unconditionally, at
  every compatibility level tried. There is a real, engine-verified but unrelated
  silent-failure shape in the same clause: a `WITH` column (of *any* type, `json`
  included) whose path resolves to a JSON object/array returns `NULL` instead of
  erroring unless the column definition carries the `AS JSON` modifier - but that
  is generic `OPENJSON` behavior predating the native type and not statically
  decidable, since whether a given path is object/array-valued at runtime depends
  on the JSON document's shape, not on anything in the catalog.

* **`StringSplitArgumentRuleId` family broadened beyond separator length -
  argument-type validation and 3-argument-form engine-version gate shipped;
  the `REGEXP_*` MAX-argument fold-in stays killed.** Oracle-confirmed
  (Docker, SQL Server 2022 and 2019): `STRING_SPLIT`'s first two arguments
  (string, separator) only accept character-family types - a non-character
  literal or a declared local variable/parameter of a non-character type in
  either position raises Msg 8116 at compile/bind time, a declared-type
  check independent of the argument's actual runtime value. The optional
  third argument (`enable_ordinal`) only accepts a compile-time constant
  (any variable or column reference anywhere in the expression raises Msg
  8748, confirmed to fail even at `CREATE/ALTER PROCEDURE` time when the
  reference is a procedure parameter); a constant literal whose type isn't
  int/bit raises Msg 8116, and a constant int/bit value other than 0 or 1
  raises Msg 4199. Separately, the 3-argument form itself does not exist
  before SQL Server 2022: on a SQL Server 2019 engine, any call passing a
  third argument at all - regardless of its value, including a literal 0,
  1, or NULL - raises Msg 8144 ("too many arguments"), before any of the
  other three checks would even apply. The gate is the connected engine
  instance's own major version (`SERVERPROPERTY('ProductMajorVersion')`),
  not the database's compatibility level - a SQL Server 2022 engine still
  accepts the 3-argument form with the database's compatibility level
  dropped to 150, oracle-confirmed. All four checks (argument type x2,
  enable_ordinal constant-only, enable_ordinal type, enable_ordinal value,
  engine-version gate) shipped as `StringSplitArgumentFindingKind` members
  alongside the original `SeparatorNotSingleCharacter`. The `REGEXP_*`
  MAX-argument fold-in from the original item was not attempted - that
  family was already killed as a false premise on the shipping engine (see
  the `REGEXP_INSTR`/`REGEXP_REPLACE`/`REGEXP_LIKE`/`REGEXP_SUBSTR` entry
  above), so there is nothing left to fold in. The MAX-width validation leg
  is the same false premise for `STRING_SPLIT` itself - oracle-confirmed a
  genuinely-MAX (10000+ byte, `REPLICATE(CAST(... AS VARCHAR(MAX)), n)`)
  input splits correctly with no truncation and no error, regardless of the
  input or separator argument's declared width.

* **`CreateDatabaseOptionConflictRuleId` — shipped for `CONTAINMENT = PARTIAL`
  + `CATALOG_COLLATION`; other `CREATE DATABASE` option pairs probed and
  found not to conflict.** Oracle-confirmed (Docker): `CREATE DATABASE db
  CONTAINMENT = PARTIAL WITH CATALOG_COLLATION = DATABASE_DEFAULT` always
  fails with Msg 12845 ("cannot specify both CONTAINMENT = PARTIAL and
  CATALOG_COLLATION"), decidable purely from the statement's own option
  list, the same shape as `RestoreOptionConflictRuleId` — closes the
  `CREATE DATABASE` leg of item 49. The conflict fires before the server-level
  "contained database authentication" check (confirmed with that
  `sp_configure` value at 0), so it isn't gated by server config. Also
  tested and found to **not** conflict: `FILESTREAM` + `LEDGER`,
  `CONTAINMENT = PARTIAL` + `FILESTREAM`, `CONTAINMENT = PARTIAL` +
  `LEDGER`. Not explored: `MAXSIZE`/`EDITION`/`SERVICE_OBJECTIVE` (Azure SQL
  Database syntax, likely inapplicable to on-prem `CREATE DATABASE`) and
  `PERSISTENT_LOG_BUFFER` (requires persistent-memory hardware unavailable
  on the local Docker instance) — left open only if a concrete need for
  Azure SQL Database or PMEM-hardware coverage comes up, not proactively.

* **`ViewCheckOptionContradictionRuleId` — shipped.** Oracle-confirmed
  (Docker): `CREATE VIEW dbo.V AS SELECT id, amt FROM dbo.T WHERE amt > 10
  WITH CHECK OPTION` followed by `INSERT INTO dbo.V (id, amt) VALUES (1, 5)`
  fails with Msg 550 regardless of the target table's own data — the
  rejection is a property of the literal against the view's own `WHERE`
  clause, not of runtime state. Scope: the view's `WHERE` clause must
  reference exactly one column with a literal-comparable range (comparison/
  `BETWEEN`/AND/OR, folded via the shared `CheckConstraintDomainFolder`),
  the `INSERT` must carry an explicit column list (no default-order
  guessing), and the assigned value must itself be a literal — a parameter
  or expression is silently skipped rather than guessed at. `UPDATE ...
  SET` is covered the same way; the statement's own `WHERE` clause is
  irrelevant to whether the *written* value would qualify. A view without
  `WITH CHECK OPTION` never fires even when its `WHERE` clause would be
  violated by the same literal, since the engine doesn't enforce it there.

* **`RestoreOptionConflictRuleId` — shipped for `RECOVERY`/`NORECOVERY`/
  `STANDBY` pairwise conflicts on `RESTORE`.** Oracle-confirmed (Docker):
  every pairing among the three always fails with Msg 3031 ("Option '...'
  conflicts with option(s) '...'"), decidable purely from the statement's own
  `WITH` clause. `RESTORE...CREATE DATABASE` forbidden option combinations
  remain open.

* **`BackupOptionConflictRuleId` (`BACKUP DATABASE ... WITH DIFFERENTIAL,
  COPY_ONLY`) — shipped, then removed as a false premise found by reading
  real code and re-verifying against a real engine.** The rule assumed
  `DIFFERENTIAL` + `COPY_ONLY` on the same `BACKUP DATABASE` statement always
  fails (Msg 3035, "no current database backup") purely from the statement's
  own option list. Oracle-confirmed (Docker) that premise is false: once a
  prior full backup of the database exists, `BACKUP DATABASE ... WITH
  DIFFERENTIAL, COPY_ONLY` succeeds and produces a genuine copy-only
  differential backup (`msdb.dbo.backupset` shows `is_copy_only = 1` and a
  populated `differential_base_lsn` on the same row). Msg 3035 fires
  identically with or without `COPY_ONLY` on a database that has never had a
  full backup at all — the failure is a fact about backup *history*
  (runtime/database state), not the statement's own text, so it is not
  decidable the way the rule assumed and falls outside this tool's
  catalog/AST-only scope. The existing regression test only ever exercised a
  fresh scratch database with no prior full backup, so it could not have
  distinguished "COPY_ONLY causes this" from "no full backup exists yet
  causes this" - exactly the missing negative/control case test-check.md
  calls for. Removed end-to-end (scanner, finding, SARIF/Readable/RuleCatalog
  wiring, rule doc, tests) rather than patched, since the rule's only check
  was this one false premise.

* **`ROUND` with a length beyond the digits of the value — not shipped.** The
  zero it returns for `INT`, `BIGINT`, `MONEY` and `DECIMAL` values is the
  correctly rounded result, and the cases that cannot be represented raise
  Msg 8115 instead of returning a wrong value.

* **`TvfCallArgumentMismatchRuleId` — shipped.** Oracle-confirmed (Docker): an
  inline table-valued function declared `(@p VARCHAR(3))` called as
  `dbo.probe_itvf('hello')` returns `'hel'` — the 5-character literal is
  silently truncated to the parameter's declared width with no error, the
  same shape as the shipped forward-direction EXEC call-site rule
  (`ProcCallArgumentMismatchRuleId`). Only inline TVFs are in scope (matched
  via `TableValuedFunctionKind.Inline`) - multi-statement and CLR TVFs are
  not. Arguments are always positional in T-SQL (no named-parameter syntax
  for functions), and there are no OUTPUT parameters, so the scanner is
  simpler than its EXEC-call-site sibling: no name/position matching table,
  no writeback direction. Only a literal or a locally-scoped variable
  argument is resolved to a static type - a column-reference argument (e.g.
  a correlated `CROSS APPLY` argument) resolves to an unknown type and is
  silently skipped rather than guessed at. Fixed a pre-existing catalog gap
  while shipping this: `CatalogBuilder` only ever registered
  `ProcedureParameterInfo` (via `AddProcedureParameters`) for
  `CREATE/ALTER PROCEDURE`, never for `CREATE/ALTER FUNCTION` (scalar or
  table-valued) even though `FunctionStatementBody` is itself a
  `ProcedureStatementBodyBase` - so `catalog.TryGetProcedureParameters` was
  silently empty for every function scope, including a function's own
  formal parameters when resolving dynamic SQL folding state inside its own
  body.

* **The same rule covers scalar user-defined function calls.** Checked on
  SQL Server 2022 and 2025: `dbo.f(@p VARCHAR(3))` called with a `VARCHAR(10)`
  column, variable or the literal `'hello'` returns `'hel'` with no error
  (so a literal is silent truncation too, not a compile error), and a
  `DECIMAL(10,4)` column or variable into `DECIMAL(5,2)` returns `1.2300` for
  `1.2345`. An `INT` column holding 300 into a `TINYINT` parameter raises
  error 220 (loud, not reported). Under `SET NUMERIC_ROUNDABORT ON` the
  decimal case raises error 8115, so the finding is not reported there;
  the same suppression now applies to the table-valued form. Arguments
  are resolved with the enclosing query's scope, so column arguments are
  classified; a call is matched only when the callee is a scalar function in
  the catalog.

* **`STRING_AGG` result type modeled in `BuiltinFunctionTypeResolver`/
  `ScalarExpressionResolver` — not a standalone rule.** Oracle-confirmed
  (Docker) via `sys.dm_exec_describe_first_result_set`: when neither the
  value expression nor the separator is MAX-typed, `STRING_AGG`'s result is
  capped at `VARCHAR(8000)`/`NVARCHAR(4000)` regardless of aggregated row
  count — a structural fact about the type, not something that needs
  row-count analysis. A MAX-typed value expression removes the cap
  (`VARCHAR(MAX)`/`NVARCHAR(MAX)` result). A MAX-typed separator is not a
  "no cap" case at all — it's a compile-time reject (Msg 8734, "Separator
  parameter for STRING_AGG cannot be large object type"); the separator
  argument must also be a literal or variable (Msg 8733), never an arbitrary
  expression. Teaching the type resolver this cap feeds the existing
  variable-assignment `WriteLossFinding` (`LengthTruncation`) machinery
  automatically for any `SET`/`DECLARE` assigning an uncapped `STRING_AGG`
  result into a narrower target — no bespoke scanner needed.

* **`OnlineRebuildLegacyLobRuleId` — shipped for `ALTER TABLE ... REBUILD
  WITH (ONLINE = ON)`, `ALTER INDEX ALL ... REBUILD WITH (ONLINE = ON)`
  (Msg 2725), `ALTER TABLE ... ALTER COLUMN ... WITH (ONLINE = ON)`
  (Msg 11427), and `DROP INDEX ... WITH (ONLINE = ON)` (Msg 2725).**
  Oracle-confirmed (Docker): a table carrying a TEXT/NTEXT/IMAGE column
  always fails an online rebuild that touches its clustered index or heap,
  because that always includes every column. `ALTER TABLE ... REBUILD` and
  `ALTER INDEX ALL ... REBUILD` both rebuild the clustered index/heap and so
  both fail; a single named index's own `REBUILD WITH (ONLINE = ON)` only
  fails if that specific index's own key/include list carries the legacy
  large-object column - oracle-confirmed a nonclustered index that does not
  reference the column rebuilds online successfully even while the table
  carries one (this narrower single-index shape remains open). `ALTER
  COLUMN ... WITH (ONLINE = ON)` fails online if the column's type either
  currently is, or is being converted into, TEXT/NTEXT/IMAGE -
  oracle-confirmed both directions (staying TEXT/NTEXT/IMAGE, and converting
  a non-LOB column into one) fail identically. `DROP INDEX ... WITH
  (ONLINE = ON)` fails the same way only for a *clustered* index (which
  always carries every column of the table); a nonclustered index's online
  drop is unconditionally rejected for an unrelated reason (Msg 3745, "only
  a clustered index can be dropped online") regardless of any LOB column, so
  that path is deliberately not flagged by this rule. Decidable purely from
  the target table's own catalog column types (and, for `ALTER COLUMN`, the
  statement's own before/after declared types); no data inspection needed.
  Fixed a pre-existing bug while shipping the `DROP INDEX` leg: a plain
  `CREATE [CLUSTERED] INDEX` statement never set `CatalogIndex.IsClustered`
  at all, so a clustered index created that way was cataloged as
  non-clustered.

* **`UnpivotExactTypeMismatchRuleId` — shipped (Msg 8167).** Oracle-confirmed
  (Docker): every column named in an `UNPIVOT` IN-list must share exactly
  the same type - base type, length/precision/scale, and collation all
  included - not just implicit-convertibility. `INT` vs `BIGINT` conflicts,
  `VARCHAR(10)` vs `VARCHAR(20)` conflicts, and two `VARCHAR(10)` columns
  under different collations conflict, even though every one of those pairs
  converts freely elsewhere (comparison, assignment). Decidable directly
  from the source table's own catalog column types; only the simple
  `UNPIVOT` case over a plain named table is modeled - a derived table or
  subquery as the `UNPIVOT` source is not resolved and is silently skipped
  rather than guessed at.

* **`SchemaboundAliasTypeRuleId` — shipped (Msg 2792).** Oracle-confirmed
  (Docker): a `WITH SCHEMABINDING` `CREATE`/`ALTER FUNCTION` can never
  declare a parameter, a scalar `RETURNS` type, or a multi-statement
  table-valued `RETURNS @table` column using a `CREATE TYPE ... FROM` alias
  - the statement fails to compile regardless of the alias's own underlying
  type. The message's "CLR type" wording is misleading; the type tested was
  a plain `CREATE TYPE ... FROM int` alias, not CLR. Since the function
  never comes into existence, there's no live-catalog "referenced by a
  schemabound object" state to detect after the fact - the rule is a
  param/return-type check on the schemabound declaration itself.
  `CREATE VIEW`/`CREATE TRIGGER` have no parameter or return-type
  declarations of their own, so this family applies to `CREATE FUNCTION`
  only. The "invalid parsed type name" half of the original bullet was not
  separately tested.

* **`SparseColumnDisallowedTypeRuleId` — shipped (Msg 1731).**
  Oracle-confirmed (Docker): a `SPARSE` column can never be
  `TEXT`/`NTEXT`/`IMAGE`/`GEOMETRY`/`GEOGRAPHY` (per the engine's own error
  text) or `TIMESTAMP`/`ROWVERSION` (confirmed separately, not named in the
  message). `XML`, `HIERARCHYID`, and `SQL_VARIANT` are all oracle-confirmed
  to remain allowed as sparse - don't add them to the disallow-list.
  Decidable purely from the column's own declared type and `SPARSE` flag.
  General hand-authored CLR user-defined types (beyond the built-in spatial
  types) are not modeled and so are not covered by this rule.

* **`LegacyLobUtf8CollationRuleId` — shipped (Msg 4188).** Oracle-confirmed
  (Docker): a TEXT/NTEXT column's effective collation can never carry the
  `_UTF8` or `_SC` (supplementary-character-aware) flag, whether that
  collation comes from an explicit column-level `COLLATE` clause or from the
  database's own default collation. Fixed a pre-existing bug in
  `SqlTypeReferenceResolver` while shipping this: TEXT/NTEXT were missing
  from `IsStringOrBinaryFamily`, so an explicit column-level `COLLATE`
  clause on a TEXT/NTEXT column was silently dropped and never reached the
  resolved `SqlType` at all.

* **`DropProtectedObjectRuleId` — shipped for `DROP SCHEMA` non-empty (Msg
  3729) and `DROP ROLE` against a fixed database role (Msg 15150).**
  Oracle-confirmed (Docker): `DROP SCHEMA` fails unconditionally while any
  table, view, procedure, function, table-valued function, or synonym this
  scan also saw defined in that schema still exists - `IF EXISTS` on the
  `DROP SCHEMA` statement does not suppress this, since it only guards
  against the schema itself not existing, not against it being non-empty.
  Decidable from the same-scan catalog: `DatabaseCatalog.SchemaOwnsAnyKnownObject`
  checks tables/views/table-valued functions/procedures/synonyms recorded
  under that schema name. `DROP ROLE` against any of the nine fixed database
  roles (`db_owner`, `db_accessadmin`, `db_securityadmin`, `db_ddladmin`,
  `db_backupoperator`, `db_datareader`, `db_datawriter`, `db_denydatareader`,
  `db_denydatawriter`) always fails, unconditionally - oracle-confirmed via
  `sys.database_principals.is_fixed_role`; a closed, engine-fixed name list
  needing no catalog lookup at all. `DROP ROLE public` is not a reachable
  shape - `public` is a reserved keyword there and the statement itself is a
  parse error (Msg 156), not a semantic rejection. The remaining sibling leg
  (`DROP EXTERNAL DATA SOURCE`/`DROP EXTERNAL FILE FORMAT` blocked by a
  dependent external table) is still open - see `detection-tasklist.md`.

* **`AlterTableSwitchIndexedViewAlignmentRuleId` — shipped for
  Msg 11400/11401/11402/11403/11404/11405.**
  Oracle-confirmed (Docker, SQL Server 2025): if either side of an
  `ALTER TABLE ... SWITCH` is partitioned and is referenced by a
  schema-bound indexed view whose own clustered index is NOT itself
  partitioned, the SWITCH fails unconditionally (11401) - true for the
  source side and the target side alike, and true even when the other side
  of the SWITCH isn't partitioned at all. Separately, if the target table
  is referenced by more (non-disabled) indexed views than the source table,
  the SWITCH fails unconditionally (11402) - this is a raw count compare
  that runs before the engine ever checks whether any of those views'
  partitioning actually lines up, so it's decidable without column-level
  provenance. A DISABLED indexed view's clustered index does not count
  toward this check on either side (oracle-confirmed: a target-only
  disabled indexed view does not block the SWITCH) - the scanner filters
  `IsDisabled` indexes out of both the not-partitioned check and the
  reference count. Beyond that, an indexed view referencing a partitioned
  table must directly select the table's own partitioning column - not an
  expression derived from it (11403) and not a direct selection of some
  other column (11405) - resolved by parsing the view's own definition text
  and matching its select-list expression, restricted to the single-table,
  no-join case for precision. And the view's clustered index must sit on a
  partition scheme built on a partition function structurally equivalent to
  the table's own (same range direction, parameter type, and ordered
  boundary values) - oracle-confirmed this is NOT a same-scheme-name check:
  a base table and its indexed view can pick differently-named schemes over
  the same function and still switch cleanly (11400). Finally, even when
  source and target reference EQUAL counts of (non-disabled) indexed views,
  the engine additionally requires each target view to have a "matching"
  source view beyond raw count (11404) - oracle-confirmed two views that are
  each individually aligned and correctly partitioned can still fail this
  way if they don't otherwise correspond (own error text: "... but source
  table ... is only referenced by N matching indexed view(s)"). Oracle
  probing pinned "matching" down to: the same number of SELECT-list items,
  in the same order, each a structurally identical expression (bare column
  reference or literal - anything else is left undetected) with the same
  output name, plus a structurally identical WHERE clause (or none on
  either side) - column/expression order, output aliasing, and the WHERE
  predicate itself all independently break the match even when the
  partitioning column lines up fine. Resolved by parsing both views'
  definition text and comparing their query specifications structurally,
  restricted to the single-table,
  no-join, no-GROUP-BY/HAVING/TOP/DISTINCT/ORDER-BY case for precision; any
  unsupported shape resolves Unknown rather than risking a false 11404.



* **`TemporalTableHistoryIndexGapRuleId` column-mapping sibling — killed,
  the premise doesn't hold.** A system-versioned table's schema and its
  history table's schema were hypothesized to be able to drift apart
  (ordinal, type, nullability, or generated-role mismatch) while both still
  carry a live `sys.tables` pairing. Oracle-confirmed (Docker) this is not
  reachable: `ALTER TABLE ... SET (SYSTEM_VERSIONING = ON (HISTORY_TABLE =
  ..., DATA_CONSISTENCY_CHECK = OFF))` still rejects column-count, ordinal/
  name, type, nullability, and collation mismatches between the two tables
  (Msg 13523/13524/13525/13526/13531) — `DATA_CONSISTENCY_CHECK` governs
  only period-value data consistency, not schema shape, contrary to the
  assumption that turning it off bypasses schema validation. A history
  table also cannot itself carry `GENERATED ALWAYS AS ROW START/END`
  columns without its own `PERIOD FOR SYSTEM_TIME` (Msg 13509), ruling out
  the generated-role variant. And once versioning is ON, `ALTER TABLE` on
  either side that would change the current table's or history table's
  column shape is itself rejected (Msg 13548/13550/13552) — the pairing
  cannot drift after the fact either. There is no DDL path that leaves a
  live temporal pair schema-mismatched, so this sibling rule would never
  fire on any deployable database.

* **`CartesianJoinRuleId(AlwaysFalseInnerJoinPredicate)` — shipped.**
  Oracle-confirmed (Docker, SQL Server): an `INNER JOIN` whose own `ON`
  predicate the shipped `PredicateSurvivalAnalyzer.IsUnsatisfiable` classifies
  as never-true (constant-literal contradiction, or a single-column literal
  contradiction the same algebra already proves for `WHERE`/`CHECK`) compiles
  and runs, but the join contributes zero rows every time regardless of the
  tables' real data. Confirmed the same always-false predicate on a `LEFT`/
  `RIGHT`/`FULL OUTER JOIN` does NOT collapse anything — the preserved side's
  rows still survive, null-extended — so the rule is `INNER JOIN`-only by
  design, not an oversight. Scoped to both join operands being a direct
  `NamedTableReference` (same precision-first restriction the shipped
  no-predicate cartesian-join gap detection already applies to its own
  cross-join case) — a nested/derived-table operand on either side declines
  rather than guesses a display name.

* **`CartesianJoinRuleId(JoinPredicateEmptyWithWhereClause)` — shipped.**
  Oracle-confirmed (Docker, SQL Server): an `INNER JOIN`'s `ON` predicate can
  be satisfiable on its own yet still make the join provably empty once the
  statement's `WHERE` clause is taken into account — e.g.
  `... ON a.X = b.Y WHERE a.X = 5 AND b.Y = 10` returns zero rows every time,
  since the join forces `a.X = b.Y` while the `WHERE` clause pins them to two
  different constants. Scoped to a single direct equi-join edge
  (`ColumnReferenceExpression = ColumnReferenceExpression`) between two
  `NamedTableReference` operands, with numeric-literal comparisons on either
  column drawn from the `ON`+`WHERE` clauses combined into a range set per
  side; fires only when the two sides' ranges provably never overlap.
  Deliberately does not attempt string-literal ranges, transitive multi-hop
  join chains, or composite-key edges.

* **`LegacyLobConversionTargetRuleId` — shipped.**
  Oracle-confirmed (Docker, SQL Server, Msg 4189): a `CAST`/`CONVERT`/
  `TRY_CAST`/`TRY_CONVERT` expression that targets `TEXT`/`NTEXT` and carries
  a trailing `COLLATE` clause naming a UTF-8 or `_SC`
  (supplementary-character-aware) collation never compiles - confirmed
  unconditional regardless of the source value, and confirmed identical for
  the `TRY_` variants (the failure is a target type/collation legality check,
  not a runtime conversion outcome `TRY_CAST`/`TRY_CONVERT` could otherwise
  swallow).

* **`GroupByValidityRuleId(SelectList)`/`GroupByValidityRuleId(Having)`/
  `GroupByValidityRuleId(OrderBy)` — shipped.**
  Oracle-confirmed (Docker, SQL Server, Msg 8120/8121/8127): once a `SELECT`
  has a plain `GROUP BY` clause, every select-list/`HAVING`/`ORDER BY`
  expression must either be an aggregate function call or shape-identical to
  one of the `GROUP BY` expressions - confirmed the engine's matching is
  genuinely expression-shape based (`GROUP BY Id + 1` covers `SELECT Id + 1`
  but not `SELECT Id + 2`), and confirmed SQL Server has no
  functional-dependency-on-primary-key exception (grouping by a table's full
  primary key does not exempt its other columns, unlike some other database
  engines). Scoped to a plain `GROUP BY` (`GroupByOption.None`, no
  `ROLLUP`/`CUBE`/`GROUPING SETS`, whose validity rules differ and were not
  investigated).

* **`OuterJoinPredicateCollapseRuleId` — shipped, scoped to the WHERE clause
  only, and to AND-conjuncts that are not themselves wrapped in an OR.**
  Oracle-confirmed (Docker, SQL Server 2025) with self-contained
  `DECLARE @t TABLE`/`VALUES` queries: a `WHERE`-clause comparison, `LIKE`,
  `IN`, or `BETWEEN` predicate against a bare column reference on an
  `OUTER JOIN`'s null-supplying side discards every row where that join
  found no match (three-valued logic: the predicate evaluates `NULL`, and
  `WHERE` drops `NULL` the same as `FALSE`), for `LEFT OUTER JOIN`,
  `RIGHT OUTER JOIN`, and `FULL OUTER JOIN` alike - confirmed to make the
  query's actual row set identical to the equivalent `INNER JOIN`. Also
  confirmed NOT to fire, and the scanner does not fire, when: the predicate
  is `OR`-ed with a guard on any column of the same alias (`OR <col> IS
  NULL`) — confirmed unmatched rows survive; the null-supplying column is
  wrapped in a function (`ISNULL(...)`/`COALESCE(...)`) rather than referenced
  bare, since the scanner only matches a direct `ColumnReferenceExpression`
  operand; or the predicate lives in a *subsequent* join's own `ON` clause
  rather than in `WHERE` — oracle-confirmed a predicate on an earlier join's
  null-supplying alias inside a later join's `ON` clause does not eliminate
  the earlier join's unmatched row (an `ON` clause failing only means no
  match for that specific join, not exclusion of the row already produced
  upstream), unlike the same predicate in `WHERE`.

  Scope narrowed deliberately at the `OR` boundary: an `OR`-wrapped
  conjunct can have an "escape hatch" disjunct unrelated to the
  null-supplying side (oracle-confirmed: `WHERE b.status = 'active' OR
  a.flag = 1` keeps the unmatched row alive when `a.flag = 1`, even with no
  `IS NULL` guard on `b`), so proving collapse under `OR` requires proving
  every disjunct fails for a null-extended row - not attempted in this pass.
  Any conjunct that is itself an `OR` (after unwrapping parens) is skipped
  entirely, including the guarded case, rather than risk a false positive by
  reasoning about disjunct coverage. `NOT`-wrapped conjuncts are skipped for
  the same reason. `HAVING` clauses and `ON` clauses of the join whose own
  null-supplying side is referenced are out of scope for this rule (an
  `ON`-clause predicate on the null-supplying side of its *own* `OUTER JOIN`
  is the ordinary, correct way to write a conditional outer join and does
  not collapse anything).

* **`TRANSLATE` in the bounded-string-builtins truncation family — killed,
  the premise doesn't apply to this function.** `REPLICATE`/`REPLACE`/
  `SPACE` are already shipped (`BoundedStringBuiltinTruncationScanner`)
  because each can produce a result *longer* than any single input argument
  (repetition/replacement growth), so a non-MAX declared return type's fixed
  8000/4000-byte cap can provably be exceeded. `TRANSLATE` cannot: it is a
  strict 1:1 character substitution, so its result's actual length always
  equals its input argument's actual length — oracle-confirmed (Docker) via
  `sp_describe_first_result_set`: for a non-MAX input, `TRANSLATE` always
  declares its return type at the full cap (`varchar(8000)`/`nvarchar(4000)`)
  *regardless of the input's own declared width* (a `varchar(10)` input
  still describes as `varchar(8000)`), and for a MAX-typed input it declares
  `varchar(max)`. Since the input's actual data can never be longer than its
  own bounded declared type, and `TRANSLATE`'s declared return width is
  always at least that wide, the runtime result can never exceed the
  declared cap — no silent truncation is reachable for any input. Confirmed
  with `DATALENGTH`: `TRANSLATE(REPLICATE(CAST('a' AS varchar(max)), 9000), 'a','b')`
  preserves the full 9000 bytes (declared `varchar(max)`, no cap at all).

* **`REGEXP_INSTR`/`REGEXP_REPLACE`/`REGEXP_LIKE`/`REGEXP_SUBSTR` MAX-typed
  argument rejection — killed, the premise is false on the shipping
  engine.** Oracle-confirmed (Docker, SQL Server 2025 RTM-CU8): none of the
  four `REGEXP_*` functions reject a `VARCHAR(MAX)`/`NVARCHAR(MAX)` argument
  at bind time or any other time. All four were exercised against a
  genuinely-MAX (16003-byte, built from `CAST(... AS VARCHAR(MAX))`
  concatenation, not a constant-folded `REPLICATE` that would itself silently
  cap at 8000) source string and all returned correct results:
  `REGEXP_INSTR` found the match at position 16001, `REGEXP_REPLACE` and
  `REGEXP_SUBSTR` operated correctly across the full 16003-byte input, and
  `REGEXP_LIKE` (a predicate, only usable in a boolean context like `WHERE`,
  not a directly `SELECT`-able scalar) matched correctly. No compile error,
  no truncation, no silent misbehavior at any tested length. Not a design
  gap — a false premise; there is nothing here to detect on the current
  engine.

* **`StringConcatNullRuleId` sibling for XML generation NULL coercion —
  killed as originally framed; the generation direction doesn't coerce at
  all.** Oracle-confirmed (Docker, SQL Server 2022): `FOR XML PATH` (element
  form, attribute form via `[@Name]`, and the `FOR XML PATH('')` string-
  concatenation idiom) never coerces a NULL source to empty string — a NULL
  column value's element/attribute is omitted from the output entirely by
  default, and `ELEMENTS XSINIL` makes that omission explicit as
  `xsi:nil="true"` rather than emitting an empty tag. The actual coercion
  lives one step later and on the read side only: `.value()` extracting a
  node that is present but marked `xsi:nil="true"` returns an empty string,
  not `NULL` (confirmed: `LEN(...)` on the extracted result is `0` and
  `IS NULL` is false) — genuinely silent, but a fact about the runtime XML
  *instance data* (does this particular document's node actually carry
  `xsi:nil`), not about the code or catalog; a `.value()` call against an
  untyped `xml` column can't be scored without inspecting stored document
  content, which is out of this tool's decidability bar. The one variant
  that stays within catalog+code (no data content needed) — a `.value()`
  call whose target element/attribute is declared `nillable="true"` in a
  `CREATE XML SCHEMA COLLECTION` that the source column is bound to — would
  need XML Schema Collection/XSD `nillable` modeling in the catalog builder
  that does not exist today (no `CREATE XML SCHEMA COLLECTION` modeling
  anywhere in the codebase), and hand-authored schema-bound typed `xml`
  columns are rare. Not re-proposed as scoped; a future schema-collection
  modeling effort could revisit the narrow nillable-element case.

* **System-versioned temporal period-column contract violations — killed,
  engine-guaranteed unreachable (and half the premise doesn't exist).**
  Oracle-confirmed (Docker, SQL Server 2022): SQL Server does not implement
  SQL:2011 `BUSINESS_TIME` (application-time) periods at all —
  `PERIOD FOR BUSINESS_TIME (...)` is a plain parser error (Msg 102,
  "Incorrect syntax near 'BUSINESS_TIME'"), not a DDL-time semantic
  rejection; there is no such T-SQL construct for a scanner to ever see, in
  a live catalog or otherwise. The `SYSTEM_TIME` half fares no better as a
  live-catalog finding: every contract violation named — a missing period
  column (Msg 13507, end/start column name not matching the
  `GENERATED ALWAYS AS ROW START/END` column), a period column not declared
  `GENERATED ALWAYS AS ROW START/END` (Msg 13504, "definition missing"), and
  a start/end precision mismatch (Msg 13513, "period columns cannot have
  different datatype precision") — is a synchronous `CREATE TABLE` hard
  failure, confirmed independently for all three. (Collation is not a
  distinct axis here: `SYSTEM_TIME` period columns are constrained to
  `DATETIME2`, which carries no collation.) No live catalog can ever contain
  a system-versioned table with a contract-violating period column, and no
  live catalog can ever contain a `BUSINESS_TIME` period at all — not a
  design gap, a false premise on both counts.

* **CLR table-valued function signature drift — killed, engine-guaranteed
  unreachable.** Oracle-confirmed (Docker, SQL Server 2022, `clr strict
  security` off): every path that could let a CLR TVF's declared SQL
  signature disagree with its assembly method's real signature is a
  synchronous hard failure, on both sides of the boundary. `CREATE FUNCTION
  ... EXTERNAL NAME` itself validates the declared T-SQL parameter types
  against the CLR method's real parameter types at creation (Msg 6552,
  "T-SQL and CLR types for parameter ... do not match") — the function is
  never created if they disagree, so the "declared signature drifts from a
  pre-existing correct binding" premise can't even get started this way.
  For the "assembly changes under an existing function" direction:
  `ALTER ASSEMBLY ... FROM <new bytes>` re-validates every dependent CLR
  routine's method signature against the new assembly and hard-fails (Msg
  6270, "the required method ... was not found with the same signature in
  the updated assembly") if a parameter type changed — confirmed with
  `WITH UNCHECKED DATA` too (that option does not relax method-signature
  checking, only UDT serialization-format checking). The same ALTER ASSEMBLY
  validation also covers a TVF's `FillRowMethodName` callback independently
  of the main method's own parameters — changing only the fill-row method's
  output parameter type is caught with the identical Msg 6270. There is no
  `DROP ASSEMBLY`-without-dropping-dependents path either (the engine
  refuses to drop an assembly while a function still references it). Since
  creation, assembly replacement, and the TVF's own row-shape callback are
  all synchronously checked and any mismatch is rejected outright, no live
  catalog can ever contain a CLR TVF whose declared signature disagrees with
  its assembly's real method signature — not a design gap, a false premise.

* **`VariableLengthKeyColumnExceedsKeyLimit` sibling for table in-row row
  size — killed, engine-guaranteed unreachable.** Oracle-confirmed (Docker,
  SQL Server 2022): unlike the index-key-length case (`CREATE INDEX` only
  warns, deferring the real failure to a later `INSERT`/`UPDATE`), the
  table-row-size boundary is enforced synchronously at DDL time and never
  produces a live catalog defect to find. A table built only from types that
  cannot be pushed off-row (fixed-length `char`/`binary`/numeric/date columns)
  hard-fails `CREATE TABLE`/`ALTER TABLE ADD COLUMN`/`ALTER COLUMN` the
  moment the minimum row size (fixed-column bytes + row header + null bitmap
  + per-variable-length-column 2-byte offset overhead, all variable columns
  assumed empty) exceeds 8060 bytes (Msg 1701, "Creating or altering table
  ... failed because the minimum row size would be N ... This exceeds the
  maximum allowable table row size of 8060 bytes") — confirmed for both
  `CREATE TABLE` and a subsequent `ALTER TABLE ADD COLUMN` against an
  already-live table (the `ALTER` is rejected outright and the table is left
  unchanged, not partially applied). For tables whose declared width comes
  from variable-length (`varchar`/`nvarchar`/`varbinary`, non-MAX) columns,
  there is no failure and no warning at all, at either `CREATE TABLE` time or
  at `INSERT` time with data that actually fills every column to its
  declared max (confirmed: a two-column `varchar(4000)`/`varchar(4060)`
  table accepted a full-width insert with no error) — SQL Server's
  row-overflow storage (in place since SQL Server 2005) silently pushes
  variable-length column data off-row as needed, so the declared-max-sum
  arithmetic that drives the shipped key-limit rule has no analogous defect
  to report here. Because every path that could create or widen a
  minimum-row-size violation is a synchronous hard failure, no table with
  this shape can ever exist in a scanned live catalog — not a design gap,
  a false premise for this tool's live-catalog scan model.

* **`sys.columns.is_ansi_padded` is not scoped to string/binary types, and
  `ALTER COLUMN` (not just `CREATE TABLE`/`ADD COLUMN`) resets it in place.**
  Oracle-confirmed (Docker, SQL Server 2022): every column created while
  `SET ANSI_PADDING` is `OFF` - including a plain `INT` column, where the flag
  has no behavioral meaning at all - carries `is_ansi_padded = 0`, so a rule
  reading this catalog column must gate on the column's own type category
  (`VARCHAR`/`NVARCHAR`/`VARBINARY`) or it false-positives on unrelated
  numeric/date columns. Separately, running `ALTER TABLE ... ALTER COLUMN`
  against an already-`OFF` column while `SET ANSI_PADDING ON` is in effect
  resets `is_ansi_padded` to `1` in place - it is not a permanent, only-at-
  creation snapshot the way the shipped `ColumnAnsiPaddingOffRuleId` fix
  guidance depends on being reversible; no `DROP`/recreate is required.

* **Partition function parameter type mismatch — killed, engine-guaranteed
  unreachable.** Oracle-confirmed (Docker, SQL Server 2022): the partitioning
  column's type/precision/scale/collation is checked against the partition
  function's own parameter at every DDL surface that could introduce a
  mismatch, and each one hard-fails instead of allowing drift. `CREATE
  TABLE ... ON scheme(col)` and `CREATE INDEX ... ON scheme(col)` both reject
  a column whose type disagrees with the function's parameter type (Msg
  7726) or whose collation disagrees (Msg 7727) - confirmed for base type,
  decimal precision/scale, and collation independently. `ALTER TABLE ALTER
  COLUMN` on the partitioning column itself (or on a column a persisted
  computed partitioning column depends on) is unconditionally blocked (Msg
  5074/4922, "object is dependent on column") regardless of what the new
  type would be - even a same-shape re-declaration. There is no `ALTER
  PARTITION SCHEME`/`ALTER PARTITION FUNCTION` surface that touches the
  parameter's type. Since both creation and mutation paths are closed, a
  live catalog can never contain this mismatch, so the finding this task
  would produce could never fire - not a design gap, a false premise. Do not
  re-propose without new evidence (e.g. a cross-version restore/attach path)
  that reintroduces drift outside these DDL surfaces.

* **`ProcCallArgumentMismatchRuleId` TVP sibling: the call-boundary type
  itself can never mismatch by shape, only by identity, and identity
  mismatches always hard-error.** Oracle-confirmed (SQL Server 2025, Docker):
  a table-valued parameter argument must be a variable declared with the
  exact same user-defined table type as the parameter - passing an
  ad-hoc `DECLARE @t TABLE(...)` variable, or a variable typed with a
  same-named-but-differently-defined type from another database, both fail
  identically with `Operand type clash` at compile time regardless of
  whether the column shapes actually agree, so there is no data-dependent
  silent shape mismatch to catch at the boundary itself. The real silent
  loss is one step earlier: an `INSERT ... VALUES` into the caller's typed
  table variable is an ordinary assignment into the type's own declared
  columns, and non-length narrowing (numeric scale rounding, Unicode-to-
  non-Unicode `?` replacement, temporal precision/offset loss) is silent
  there exactly like any other INSERT - oracle-confirmed on all three
  kinds. String/binary length overflow is the one WriteLoss kind excluded:
  unlike a scalar variable assignment, SQL Server raises a hard "String or
  binary data would be truncated" error for a table variable, so it's never
  silent (oracle-confirmed). Shipped as `ProcCallTableValuedArgumentMismatchScanner`,
  scoped to `INSERT ... VALUES` population of a table variable later passed
  as a TVP argument to a resolved EXEC call; `INSERT ... SELECT` population
  is recorded to the skip ledger rather than guessed at, since resolving
  arbitrary SELECT-list column types needs the full FROM-scope lineage
  machinery this family doesn't otherwise depend on.

* **`IndexDesignFindingKind.NoRecomputeStatistics` already covers `CREATE
  INDEX`/`ALTER INDEX ... REBUILD WITH (STATISTICS_NORECOMPUTE = ON)`, not
  just `CREATE`/`UPDATE STATISTICS ... WITH NORECOMPUTE`.** Oracle-confirmed
  (Docker, SQL Server): `sys.stats.no_recompute` is set to `1` identically
  regardless of which DDL surface set it, and the index-backed statistics
  object it produces has `auto_created = 0`, same as any other index stat.
  `LiveCatalogReader` reads `sys.stats` directly, so `CatalogStatisticsInfo.NoRecompute`
  already carries this fact for every DDL origin without any code change -
  don't re-propose this as a distinct gap.

* **Dynamic Data Masking: shipped as `DynamicDataMaskingScanner`, two finding
  kinds.** `PredicateExposure` - a masked column used as a direct operand of
  a comparison/`BETWEEN`/`LIKE`/`IN`/`GROUP BY`/`ORDER BY` - oracle-confirmed
  the engine evaluates all of these against the real stored value regardless
  of the caller's `UNMASK` permission (`WHERE`, `JOIN ON`, `HAVING`, `CASE
  WHEN` conditions, `GROUP BY` distinct-group count, `ORDER BY` row order all
  leak the real value this way; `IS NULL` deliberately excluded - masking
  never changes a value's null-ness, oracle-confirmed, so it leaks nothing).
  `ComputedExpressionCollapse` - a masked column wrapped in any non-bare
  expression in a SELECT-list position (arithmetic, `CAST`/`CONVERT`,
  `DATEADD`, string concatenation, `ISNULL`, an aggregate) - oracle-confirmed
  the whole expression's result collapses to the masking function's fixed
  sentinel for the expression's own output type, not a value computed from
  the underlying data, on both SQL Server 2022 and 2025. Two additional
  oracle-confirmed facts feed the rule but aren't separately modeled: `ALTER
  TABLE ... ALTER COLUMN <any DataType clause>` unconditionally drops masking
  from that column (even re-declaring the identical type), so
  `CatalogBuilder.VisitAlterColumn`'s type-changing branch clears
  `IsMasked`/`MaskingFunctionName` rather than carrying them forward; and the
  engine recognizes a fifth, undocumented masking function name, `datetime()`
  (parses, arity-checked, distinct from the four public functions
  `default`/`email`/`random`/`partial`) - not given special handling since
  the scanner treats the masking function name as an opaque catalog fact, not
  a fixed enum.

* **`RemovedSecurityStoredProcedureNames` diffed against `sys.dm_os_performance_counters`
  `'Deprecated Features'` (oracle-confirmed).** `sp_change_users_login` and
  `sp_changedbowner` are tracked and now in the set. `sp_dropalias`,
  `sp_helprotect`, and `sp_helpuser` are NOT present as `instance_name` rows
  under that counter object on the running engine version - kept in the set
  anyway since they're still real deprecated names, just not corroborated by
  this particular source; don't re-run this diff expecting a different
  answer without a version change.

* **`CatalogBuilder`'s column-nullability fallback: shipped, branch-aware.**
  Oracle-confirmed (Docker, SQL Server 2025): a `CREATE TABLE` column with no
  explicit `NULL`/`NOT NULL` is created `NOT NULL` under `SET
  ANSI_NULL_DFLT_OFF ON`, `NULL` under `SET ANSI_NULL_DFLT_ON ON`, `NOT NULL`
  under `SET ANSI_NULL_DFLT_ON OFF` (this also flips it), and otherwise
  inherits the database's own `sys.databases.is_ansi_null_default_on`
  (`DatabaseCatalog.IsAnsiNullDefaultOn`). `SET ANSI_NULL_DFLT_OFF OFF` is a
  no-op on the real engine - it does not revert to `NULL`, it leaves whatever
  was already in effect untouched - and `AnsiNullDfltFlowResolver` mirrors
  that asymmetry (oracle-confirmed); `SET ANSI_NULL_DFLT_ON, ANSI_NULL_DFLT_OFF`
  combined in one statement is not legal T-SQL at all (confirmed - a syntax
  error), so no combined-flag ambiguity to model. A computed column with no
  explicit `NULL`/`NOT NULL` is excluded from this fallback entirely and
  always defaults to `NULL` regardless of `ANSI_NULL_DFLT` or the source
  expression's own nullability (oracle-confirmed against `PERSISTED` and
  non-`PERSISTED` computed columns alike); an explicit `NULL`/`NOT NULL` on a
  `PERSISTED` computed column is still honored normally. `ANSI_NULL_DFLT`
  governs plain `CREATE TABLE` only - `ALTER TABLE ADD` columns, table
  variables (`DECLARE @t TABLE`), `CREATE TYPE ... AS TABLE`, and a
  multi-statement table-valued function's `RETURNS @t TABLE(...)` all
  unconditionally default to `NULL` regardless of session or database
  `ANSI_NULL_DFLT`/`ANSI_NULL_DEFAULT` state (oracle-confirmed, including
  `ALTER TABLE ADD` on an empty table with the database-level option flipped
  both ways); `CatalogBuilder` passes `defaultNullable: true` unconditionally
  at each of those four call sites rather than resolving it. Tracking goes through
  the shared
  `AnsiNullDfltFlowResolver` (`Common/AnsiNullDfltFlowResolver.cs`), built
  on the same `ProcedureBodyFlowWalker`/`IStatementFlowPolicy` branch-merge
  walker already used for `SET ANSI_NULLS`/`SET QUOTED_IDENTIFIER` tracking -
  a `SET ANSI_NULL_DFLT_*` inside an `IF`/`WHILE` branch that cannot have run
  does not leak into code after it, and each procedure/function/trigger body
  is its own flow scope (an ambient `SET` in the deployment script does not
  leak into a module's body, matching that a module's later execution is a
  separate session). Like the existing `ANSI_NULLS`/`QUOTED_IDENTIFIER`
  trackers, this is not full data-flow analysis: after an `IF/ELSE` or
  `TRY/CATCH`, state conservatively reverts to whatever was true before the
  branch even when one arm is provably always taken (e.g. `IF 1=0 ... ELSE
  SET ANSI_NULL_DFLT_OFF ON` still reverts to the pre-branch value for code
  after the block) - a shared, pre-existing limit of the walker itself, not
  new to this rule. The dynamic-SQL path (`DynamicSqlTempTableDiscovery`)
  resolves the same per-statement map by call-site position in the enclosing
  module and synthesizes it as a `SET` prefix on the wrapped snippet, so an
  outer `SET ANSI_NULL_DFLT_OFF ON` still applies to a `CREATE TABLE` inside a
  later, separate `EXEC(...)` string - an explicit override inside the exec
  string itself still wins, since it's textually later. Both paths are
  oracle-verified end-to-end against a real database, including never-taken
  `IF`/`WHILE` branches and cross-batch module-body isolation
  (`CatalogBuilderAnsiNullDfltBranchOracleTests`,
  `DynamicSqlTempTableDiscoveryAnsiNullDfltOracleTests`). Two further gaps,
  both oracle-confirmed and both deliberately not modeled: (1) a calling
  session's own ambient `SET ANSI_NULL_DFLT_*` governs a called procedure's
  temp-table default whenever the body has no `SET` of its own - not
  statically decidable (the caller is arbitrary, possibly external
  application code), so the database-level fallback is the best available
  signal, matching this file's own scope rule; (2) `GOTO` truncates
  `ProcedureBodyFlowWalker`'s traversal of a statement list (it returns
  immediately on `GoToStatement`), so a statement textually after a `GOTO` -
  even one reachable via a forward label - gets no map entry and silently
  falls back to the database default instead of an in-scope `SET` that
  precedes the `GOTO`. This is a limit of the shared walker itself (all six
  `ProcedureBodyFlowWalker` consumers have it, not just this rule); fixing it
  needs real label/jump-target resolution across the walker, out of
  proportion for this rule alone.
* **Rule harness (`Reporting/RuleHarness/`): `SecurityPredicateIndexScanner`
  deliberately skips centralized confidence filtering.** It sets
  `ApplyConfidenceFilter => false` on its `RuleRunner` adapter. This is not
  an oversight — the pre-harness `ScanReportBuilder` never filtered this
  finding stream by `minimumConfidence` (confirmed against `git show HEAD`
  prior to the harness migration), so it ships at `FindingConfidence.Medium`
  by design and would otherwise vanish under the CLI's `--confidence high`
  default. Do not add it back to the default-filtered set without checking
  whether its findings still surface at `high`. (Four other catalog rules
  previously shared this same opt-out - `ColumnstoreUnsupportedColumnTypeScanner`,
  `MemoryOptimizedUnsupportedColumnTypeScanner`,
  `MemoryOptimizedUnsupportedIndexOptionScanner`, and
  `MemoryOptimizedForeignKeyScanner` - all since removed as unreachable via
  `scan-db`; see the memory-optimized structural-restrictions note above.)
* **Rule harness registration test does not check `RuleCatalog` linkage.**
  The original task description wanted reflection-enforced "registered ⇔
  invoked ⇔ in `RuleCatalog`" three-way equivalence. That third leg isn't
  soundly checkable: several finding `Kind` enums fan out to multiple SARIF
  rule ids via a `SarifRuleCatalog.XxxRuleId(kind)` switch, so one `IRule`
  doesn't map to one `RuleCatalog` entry. `RuleRegistrationTests` only
  enforces the two legs that are actually 1:1 — every `IRule` implementation
  in `SilentScan.Core` is present in `RuleRegistry.All`, and every
  registered `Id` is unique — which is what makes "implemented but never
  wired" fail loudly. Per-`Kind`→SARIF-id coverage is already exercised by
  `SarifReportWriterCoverageTests`/`RuleCatalogCoverageTests`.
* **`IFinding` lives in `Predicates`, not `Reporting`.** `PassOrderTests`
  enforces that `Predicates` (pass 3) never names the `Reporting` namespace
  (pass 4). Every finding record implements `IFinding` for the harness's
  centralized ordering/confidence-filtering, so the marker interface itself
  has to live at or below `Predicates`'s own pass — it's declared in
  `src/SilentScan.Core/Predicates/IFinding.cs`, and the harness (`IRule`,
  `RuleContext`, `RuleRunner`, `RuleRegistry`, one adapter per migrated
  scanner) lives in `Reporting/RuleHarness/` referencing it forward, not the
  other way round.
* **Always Encrypted: general comparison/predicate cases are not statically
  decidable, and the once-shipped non-enclave index/constraint/statistics
  key case (`AlwaysEncryptedKeyColumnRuleId`) has since been removed as
  unreachable via `scan-db`.** A general comparison/join/predicate against
  an enclave-required AE column, and a procedure parameter with mismatched
  declared type/length/collation/encryption metadata compared against an AE
  column, both turn out not to be statically decidable from T-SQL source at
  all: whether a connecting client has Always-Encrypted parameterization
  enabled, and what CEK/algorithm/type metadata it attaches to a given
  parameter, are TDS-protocol-level facts the driver supplies at execution
  time — nothing in a T-SQL script or stored procedure declaration carries
  them. Oracle-verified (against the standing Docker instance): a plain
  literal or `@variable` compared to an AE column always fails with the
  same generic "Operand type clash" (Msg 206) regardless of encryption
  type, enclave configuration, or whether the parameter's declared type
  matches the column - the source text alone can't distinguish "would work
  with an AE-enabled client" from "can never work." The index/constraint/
  statistics-key case looked different (a pure DDL-time catalog fact:
  RANDOMIZED column + a column encryption key whose column master key
  lacks `ENCLAVE_COMPUTATIONS`) but oracle-confirmed CREATE/ALTER always
  fails atomically for every DDL path that could produce it (CREATE TABLE,
  ALTER TABLE ADD CONSTRAINT, CREATE INDEX, CREATE STATISTICS), so the
  rejected state can never land in a live catalog either - same
  unreachability as the memory-optimized structural restrictions above.
  Likewise `AlwaysEncryptedUnsupportedColumnRuleId` (unsupported data type,
  Msg 33280; IDENTITY column, Msg 2749) - both also confirmed atomic across
  every DDL path - has been removed for the same reason.
* **Confidence stays as a label.** It feeds the SARIF tier and
  `DynamicSqlPipeline`'s downgrade of findings that rest on an assumption. There is no
  confidence filter: every finding is reported.
* **Source-context classification** (migration script vs hot-path module) —
  dropped. No signal precise enough to avoid suppressing real findings.
* **The incumbent survey is closed.** §7.9–7.11.
* **Killed candidates stay killed.** Each has its measurement in
  Appendix 9; re-read it before re-proposing one.
* **Redundant CAST/CONVERT does not rescue sargability — do not re-propose
  suppressing it.** Oracle-confirmed: a CAST to a type identical to the
  wrapped column's own still produces a Table Scan, not a Seek. See
  "Sargability and index eligibility" above.
* **A `StatementVariantParityTests`-style reflection backstop for FROM-scope
  resolution was tried and rejected.** "Does this visitor call
  `FromScopeResolver`" isn't a reflectable signal the way Create/Alter
  method-pair existence is, and "does it override
  `ExplicitVisit(QuerySpecification)`" produces mostly noise — dozens of
  unrelated scanners visit that node for reasons having nothing to do with
  FROM-clause resolution. `ResolutionContext.CteRelations`'s non-nullable
  parameter is the real gate; a reflection test would have been a weaker,
  noisier version of what the compiler already enforces.
* **"One binder" shipped.** `FromScopeResolver`/`CteResolver`/`BaseColumnResolver`
  are now the only name-resolution path predicates go through;
  `DirectBaseTableResolver` (the second, independent bypass) is deleted.
  `SelectIntoColumnResolver` was deliberately excluded, not missed — it runs
  at catalog-build time, before Lineage exists, and CLAUDE.md's pass-ordering
  rule ("catalog building resolves against tables only, never views... because
  view resolution is Lineage's job") forbids folding a catalog-time resolver
  into a Lineage-time binder. Do not re-propose merging it in.
* **`sp_prepare`/`sp_execute` recognition — not worth a rule.** Checked
  (2026-08-20) against the local test database's ~5,000-module real sample
  set: `sys.sql_modules.definition LIKE '%sp_prepare%'`/`'%sp_execute%'`
  both return 0. This driver-generated, ODBC-prepared-statement pattern
  essentially never appears in hand-written T-SQL, so a rule for it would
  ship unexercised. Do not re-propose without new evidence it actually
  occurs in real modules.
* **ScriptDom does not dynamically honor a mid-script `SET QUOTED_IDENTIFIER`
  toggle.** Oracle-confirmed by probe: `initialQuotedIdentifiers` fixes the
  lexer's quoted-identifier mode for the whole `Parse()` call; a `SET
  QUOTED_IDENTIFIER ON/OFF` statement partway through the script does not
  change lexing for what follows it in the same parse. `SqlScriptParser.
  ParseFile` already reflects this — it parses the whole file once per
  guessed initial mode and keeps whichever guess produced fewer errors, it
  does not re-guess per `GO` batch. Currently low-impact because
  `ParseFile`'s only caller is diagnostic. If a caller ever needs correct
  per-batch behavior for a script that legitimately toggles
  `QUOTED_IDENTIFIER` mid-file, split on `GO` first with
  `GoBatchSplitter.Split` and guess the mode independently per batch rather
  than once for the whole file.
* **All three hand-rolled If/While/TryCatch/GoTo/Return/Throw walkers now go
  through `ProcedureBodyFlowWalker`.** `OutputParameterScanner` and
  `ParameterReassignmentPredicateScanner` shared the exact same shape — walk
  a statement list to its end, dispatch per-construct, clone state into
  branches, merge with a policy-supplied combine rule — and now go through
  `ProcedureBodyFlowWalker`'s `IStatementFlowPolicy<TState>` (each scanner
  supplies its own state type, per-statement effect, and branch-merge
  policy). `ScopeVariableFlowTracker` is structurally different — it isn't a
  whole-list walk to a final state, it's a walk *up to a specific target
  fragment* (`ResolveUpTo`/`ResolveIntoContainer`), so that targeted-descent
  part stays bespoke; but the sub-walk it runs once it reaches the target's
  sibling statements (the old `Advance`/`AnalyzeList`/`AnalyzeIf`/
  `AnalyzeWhileToFixpoint`/`Combine`) *is* the same whole-list-to-completion
  shape, so it now also goes through `ProcedureBodyFlowWalker` via its own
  `Policy`. That required extending the walker with an opt-in fixed-point
  mode for `While` (`WhileFixpointCap`/`StatesEqual`/
  `MarkApproximateOnCapExceeded`, all defaulted so the other two policies are
  unaffected — single pass, cap 1). One accepted behavior change: the old
  `TouchesVariable`/`AllBranches` short-circuit (skip recursing into a
  branch that provably never writes the tracked variable) was dropped rather
  than turned into a fourth walker hook — it was a pure performance
  optimization, not a correctness requirement (recursing into an
  unaffected branch is a no-op on the resulting `WriteState`), and adding a
  hook solely for it would have outweighed the benefit. Watch for it if this
  scanner shows up in a profile on a large procedure body.

* **`GeneratedAlwaysColumnExplicitInsertRuleId`/`GeneratedAlwaysColumnExplicitUpdateRuleId`
  — shipped.** Oracle-confirmed (Docker SQL Server 2022) a system-versioned
  temporal table's `GENERATED ALWAYS AS ROW START`/`ROW END` period columns:
  an `INSERT` (or MERGE `WHEN NOT MATCHED THEN INSERT`) naming a period
  column in its column list with anything but `DEFAULT` fails with Msg
  13536; an `UPDATE`/MERGE `WHEN MATCHED THEN UPDATE` `SET` clause naming a
  period column fails with Msg 13537 unconditionally — `DEFAULT` is not an
  escape on the UPDATE side, only on INSERT. Confirmed the fully-implicit
  `INSERT INTO t VALUES (...)` form (no column list) is held to the same
  rule at the period column's own physical ordinal position. Confirmed a
  `SELECT`/`EXEC` row source naming a period column in its column list
  always fails (13536) regardless of the selected value, since neither can
  supply `DEFAULT`. One surprise worth recording: SQL Server checks this
  restriction at `CREATE PROCEDURE` compile time, not only at execution —
  a procedure whose body contains a non-`DEFAULT` explicit assignment to an
  already-existing period column fails to compile at all (this is *not*
  deferred name resolution's usual "objects can not-yet-exist" leniency).
  That ruled out testing this rule via stored procedures the way most other
  Oracle test fixtures do (`CREATE PROCEDURE` in the fixture's own DDL would
  itself fail to deploy) — its Oracle tests instead parse/execute each
  scenario as ad-hoc SQL text against a live-read catalog.

* **`NonPersistedComputedColumnRuleId`/`TryCastComputedColumnPredicateRuleId`
  nondeterministic-index sibling — killed, unreachable.** Hypothesized: an
  indexed view or indexed computed column referencing a nondeterministic
  expression (e.g. `NEWID()`) as a direct DDL-time hard failure worth its
  own rule. Oracle-confirmed (Docker) the failure itself is real —
  `CREATE UNIQUE CLUSTERED INDEX` on a schema-bound view selecting
  `NEWID()` fails ("yields nondeterministic results"), and `CREATE INDEX`
  on a computed column using `NEWID()` fails ("cannot be used in an
  index... because it is non-deterministic") — but SQL Server refuses to
  ever *create* the index in the first place, same shape as the temporal
  history column-mapping gap killed above. A scanner reading only a live
  catalog would never observe an indexed nondeterministic column, so there
  is no reachable bad state for a new rule to detect.

* **`IndexDesignRuleId` duplicate-column sibling — killed, unreachable.**
  Hypothesized: an index definition repeating the same column across its
  key/include/partition/order-by lists. Oracle-confirmed (Docker)
  `CREATE INDEX ... (a) INCLUDE (a)` and `CREATE INDEX ... (a, a)` both
  reject at DDL time (Msg 1909, "duplicate column names in index") — same
  unreachable-via-live-catalog shape as the two entries above. Partition-
  column and columnstore order-by-column repetition weren't oracle-tested
  and may behave differently; re-open only if one of those specific forms
  is later shown to actually succeed at create time.

* **`AnsiPaddingMismatchRuleId` broaden-to-join/equality — killed, false
  premise.** Hypothesized: the shipped rule's `LIKE` trailing-whitespace
  boundary also affects join matching, equality, and persisted-expression
  results under different `ANSI_PADDING` states. Oracle-confirmed (Docker)
  general string equality trims trailing spaces unconditionally
  (`'ab' = 'ab   '` is always true) — this is baseline ANSI SQL comparison
  behavor, not something `ANSI_PADDING` toggles. Also confirmed
  `ANSI_PADDING OFF` does not affect `varchar` storage (`DATALENGTH`
  unchanged after insert) — that setting only governs fixed-length
  `char`/`binary` padding, a different mechanism than the shipped rule's
  `LIKE` boundary. No case found where join/equality results actually vary
  by `ANSI_PADDING` state.

* **`DBCC RULE ON/OFF` deprecated-syntax sibling — killed, doesn't exist.**
  Hypothesized: `DBCC RULE ON/OFF` toggles the same legacy `CREATE RULE`/
  `sp_bindrule` mechanism already flagged elsewhere as deprecated.
  Oracle-confirmed (Docker) `DBCC RULE` is not a real DBCC statement on
  either local instance — `DBCC HELP('RULE')` returns "No help available
  for DBCC statement 'RULE'", and the syntax itself doesn't parse. The
  premise was invented, not documented.

* **`CREATE TRIGGER` on a FILESTREAM-backed table — infra-blocked, not a
  scoping question.** FILESTREAM cannot be enabled at all on SQL Server for
  Linux (`mssql-conf set filestream.share_name`/`filestream.access_level`
  both report "not supported" on both local containers) — a platform
  limitation, not a missing package. No local setup can unblock a
  FILESTREAM-dependent oracle probe; do not re-propose until that changes.

* **`ALTER INDEX ... REBUILD PARTITION = n` partition-number ceiling is
  15000, not 14999 - shipped as `QueryAntiPatternPartitionRebuildNumberExceedsCeilingRuleId`
  (universal 1-15000 range, both `ALTER TABLE ... REBUILD PARTITION = n` and
  `ALTER INDEX ... REBUILD PARTITION = n`) and
  `QueryAntiPatternAlterTableRebuildPartitionOutOfRangeRuleId` (in-range but
  above the target table's own partition count).** Oracle-confirmed
  (Docker): partition number 15000 is valid on a table whose scheme doesn't
  have that many partitions (rejected only because it didn't exist on the
  probe table, Msg 7730 - "partition number N does not exist in index");
  partition number 15001 is rejected as out of range regardless of any
  table's scheme, with the engine stating the valid range as "1 to 15000"
  (Msg 7722). Both statement forms raise the same two messages. Any rule
  encoding this ceiling must use 15000, not 14999.

* **Partition function boundary count exceeding the 15000-partition ceiling
  - killed, engine-guaranteed unreachable.** Hypothesized: a `CREATE
  PARTITION FUNCTION` with more boundary values than the engine allows
  partitions (14999 boundaries -> 15000 partitions). Oracle-confirmed
  (Docker): the engine enforces this ceiling at `CREATE`/`ALTER PARTITION
  FUNCTION` time itself - 14999 boundary values succeeds, 15000 boundary
  values (15001 partitions) is rejected unconditionally with Msg 7719,
  "CREATE/ALTER partition function failed as only a maximum of 15000
  partitions can be created." A live catalog can therefore never contain a
  partition function whose boundary count exceeds the ceiling - same
  unreachable-via-live-catalog shape as the partition function parameter
  type mismatch entry above. Only the statement-level partition-*number*
  ceiling (a literal reference exceeding 15000 in `REBUILD PARTITION = n`,
  independent of any table's actual scheme) is reachable and is shipped,
  above.

* **`DROP` against a read-only filegroup - inconclusive, not shipped.**
  Hypothesized sibling to the shipped `ALTER TABLE SWITCH` filegroup
  checks: dropping a filegroup that is currently read-only. Oracle probe
  (Docker): `DROP FILEGROUP` on a read-only-but-still-present filegroup
  fails with Msg 5042 ("filegroup is not empty"), which fires identically
  for any filegroup still carrying a data file regardless of its read-only
  state - the probe never isolated a rejection that depends specifically on
  read-only, only on the filegroup still holding a file. Do not re-propose
  without a probe that empties the filegroup first (removes its last data
  file) and then compares DROP behavior on read-only vs. read-write with no
  file present.

* **FILESTREAM data-space compatibility mismatch - infra-blocked, not
  shipped.** Sibling to the shipped `ALTER TABLE SWITCH` filegroup checks:
  a table's `FILESTREAM_ON` clause naming a filegroup that isn't marked
  `CONTAINS FILESTREAM`. Same platform limitation as the `CREATE TRIGGER`
  FILESTREAM entry above - FILESTREAM cannot be enabled at all on SQL
  Server for Linux, so no local Docker instance can create a FILESTREAM
  filegroup to oracle-verify this against. Do not re-propose until a
  FILESTREAM-capable instance is available to probe against.

* **`VectorFunctionArgumentRuleId` shipped, broadened beyond the original
  "large-object-typed operand" leg.** Oracle-confirmed (Docker, SQL Server
  2025): `VECTOR_DISTANCE`/`VECTOR_NORM`/`VECTORPROPERTY`'s vector-position
  argument(s) reject *any* non-`VECTOR(n)` type at all (Msg 8116) - not just
  large-object types. A plain `VARCHAR(10)` column, a bare string literal
  (even one holding valid vector-literal text like `'[1,2,3]'`), and
  `SQL_VARIANT` all fail identically to `VARCHAR(MAX)`; there is no implicit
  conversion from a vector-literal string into `VECTOR(n)` at these call
  sites. Also folded in a second, distinct fact found probing the same
  functions: `VECTOR_DISTANCE`'s two vector arguments must share the same
  declared dimension - a `VECTOR(3)` paired with a `VECTOR(4)` compiles but
  fails at execution for every row (Msg 42204, "The vector dimensions ...
  do not match"), independent of the row's actual data. Shipped as one rule
  family with two kinds: `NonVectorOperand` and `DimensionMismatch`.
  Separately confirmed while building this: the ScriptDom version this repo
  pins (180.78.1, used by the default parser) parses `VECTOR(n)` as a
  dedicated `VectorDataTypeReference` node, not the generic
  `SqlDataTypeReference` with `SqlDataTypeOption.Vector` the resolver
  already switched on - that existing case was unreachable dead code for
  every real scan through the default parser, silently resolving every
  `VECTOR` column/variable/CAST target to `null` (Unknown). Fixed in
  `SqlTypeReferenceResolver` directly since it blocked this rule (and any
  future vector-typed check) from ever firing on real code.

* **`SchemaWithRejectedTypeRuleId` shipped, narrower than the original item's
  premise for `OPENXML`.** Oracle-confirmed (Docker): the item assumed one
  shared `sql_variant`/spatial/legacy-LOB reject set for both `OPENXML ...
  WITH` and `OPENROWSET(BULK ...) WITH` (inline schema). The two clauses
  actually enforce different gates. `OPENROWSET(BULK ...) WITH` rejects
  `sql_variant`/`text`/`ntext`/`image` (Msg 13801), the CLR types
  `geometry`/`geography`/`hierarchyid` (Msg 13802), and `xml` (Msg 13829) -
  all three checks fire before the source file is even opened (confirmed
  against a nonexistent file path, and identically for CSV and PARQUET
  `FORMAT`), so they are pure compile-time schema checks. `OPENXML ...
  WITH`, however, only rejects the CLR types (Msg 6632,
  "CLR types cannot be used in an OpenXML WITH clause") - `sql_variant`,
  `text`, `ntext`, and `image` columns are accepted and return real rows
  against a real prepared document handle. `xml` columns are rejected too,
  but for an unrelated, context-dependent reason (element-centric mapping
  is required whenever a WITH column is typed `xml`), not a fixed type
  gate, so it is excluded from this rule to avoid a false claim. Shipped as
  one finding type with a `Kind` per (clause, rejected-type-category) pair
  covering only the combinations oracle-confirmed as a fixed, unconditional
  reject.

* **`ExecuteAtLargeObjectParameterRuleId` shipped, broader than the original
  `EXECUTE AT DATA_SOURCE`-only item.** ScriptDom (every pinned version, up
  to 180.102.0) cannot parse the elastic-query `AT DATA_SOURCE
  data_source_name` clause at all - it is not a distinguishable AST shape,
  so the rule instead targets `EXECUTE ('...', @param, ...) AT
  linked_server_name`, the syntactically parseable sibling form - oracle
  probing confirmed both forms share the identical underlying
  remote-parameter-exchange restriction, reproducing the same crash directly
  against a real `DATA_SOURCE` target as well as against a linked server.
  Oracle-confirmed (Docker, SQL Server 2022 and 2025):
  each comma-separated value after the command-text string becomes a
  remote-call parameter, independent of the command text's own type -
  passing a `VARCHAR(MAX)`/`NVARCHAR(MAX)`/`VARBINARY(MAX)`-typed local
  variable or parameter at one of those positions does not produce a clean
  error, it kills the connection with an internal engine assertion failure
  ("pilb->m_cRef == 0", memilb.cpp) instead - reproduced identically whether
  the remote target is a real linked server or an external data source, and
  regardless of whether the remote call would otherwise have succeeded (the
  crash was observed even after the remote query had already returned rows).
  A same-position `xml`-typed value is instead rejected cleanly with Msg
  9512 ("Xml data type is not supported as a parameter to remote calls").
  Fixed-length types (e.g. `NVARCHAR(100)`) and `INT` at the same position
  are unaffected. A single MAX-typed command-text argument with no
  additional parameters does not trigger the crash - only the additional,
  comma-separated parameter positions do. Shipped as one finding family with
  two kinds: `CrashesSession` and `XmlRejected`. The crash is an
  unrecoverable native fault, not a catchable `SqlException`, so the
  integration test that reproduces it runs `sqlcmd` out-of-process (via
  `docker exec`) rather than through `Microsoft.Data.SqlClient` in-process,
  since triggering it through the ADO.NET client aborts the .NET CLR itself.

* **External file-format/data-export partition column type restrictions —
  both `CREATE EXTERNAL TABLE`'s explicit column-list form and CETAS's
  select-list-inferred form shipped; the "virtual/partition column" leg
  killed, not applicable on this engine.** Oracle-confirmed (Docker, SQL
  Server 2022, PolyBase + `hadoop connectivity` + `allow polybase export`
  enabled): a `CREATE EXTERNAL TABLE (...)` column declared `SQL_VARIANT`,
  `XML`, `HIERARCHYID`, `GEOMETRY`, `GEOGRAPHY`, `NTEXT`, `TEXT`, `IMAGE`,
  `TIMESTAMP`, or a MAX-length `VARCHAR`/`NVARCHAR`/`VARBINARY` always
  fails with Msg 46518 ("The type '...' is not supported with external
  tables"), identically across `DELIMITEDTEXT` and `PARQUET` file formats
  and independent of whether `LOCATION` resolves to anything real — a
  pure declared-schema check with no format-dependent allow-list, unlike
  the originally-scoped "per file-format allow-list" premise. `CREATE
  EXTERNAL TABLE AS SELECT` rejects the identical type set on its
  select-list-inferred column types (Msg 15877, oracle-confirmed against
  a real source table). That leg is now covered too: `ModuleWalker`/
  `IModuleRule` gained one `OnEnterCreateExternalTableStatement` hook
  (mirroring the existing `OnEnterCreateTableStatement` pair) purely so
  the rule can record a CETAS statement's top-level `QuerySpecification`
  by reference; `OnEnterQuerySpecificationScope` then recognizes that
  recorded node and resolves each select-list expression's type via the
  sanctioned `Lineage/ScalarExpressionResolver.ResolveScalarType` (the
  same entry point `TypedPredicateExtractor`'s `WriteLossFinding` path
  uses), which already covers column references, `CAST`/`CONVERT`, and
  literals. A CETAS whose top-level query is a CTE (`WITH ... SELECT`)
  is recognized without any extra work, since the outer body is still a
  plain `QuerySpecification` and the CTE relation flows through the
  walker's normal scope-chain machinery. A top-level `UNION`/`UNION
  ALL`/`EXCEPT`/`INTERSECT` (`QueryExpression` is a `BinaryQueryExpression`,
  optionally wrapped in `QueryParenthesisExpression`) is also covered now:
  the statement's `QueryExpression` tree is flattened to its leaf
  `QuerySpecification` arms and each arm is recorded and resolved
  independently, oracle-confirmed (`UNION ALL`) that the engine rejects
  on any single arm's column type regardless of the others. The "virtual
  column"/`PARTITION_COLUMNS` half of the item
  is a Synapse dedicated-SQL-pool CETAS feature, not a SQL Server one:
  ScriptDom 180.102.0's `ExternalTableOptionKind` enum has no
  partition-columns member (`Distribution`, `FileFormat`, `Location`,
  `RejectSampleValue`, `RejectType`, `RejectValue`, `SchemaName`,
  `ObjectName`, `RejectedRowLocation`, `TableOptions` only), and
  `ExternalTableColumnDefinition` carries no per-column virtual/partition
  marker — out of scope under the decidable-from-SQL-Server-catalog rule,
  not a gap in this tool. Shipped as `ExternalTableUnsupportedColumnTypeRuleId`.

* **`CONTAINS`/`FREETEXT` inside an aggregate expression — shipped, real
  restriction is unconditional, not GROUP BY-scoped.** Oracle-confirmed a
  full-text predicate nested inside a non-windowed aggregate's own
  expression (typically via `CASE WHEN CONTAINS(...) THEN 1 ELSE 0 END`)
  never compiles (Msg 30082), with no `GROUP BY` needed to trigger it — the
  original item's "aggregate/GROUP BY scope" framing conflated two things;
  the actual restriction is purely about a full-text predicate nested
  inside `SUM`/`COUNT`/`AVG`/`MIN`/`MAX`/`STRING_AGG`/etc.'s own expression
  tree. Oracle-confirmed a full-text predicate inside a *windowed* aggregate
  (one with an `OVER` clause) is unaffected and compiles fine — deliberately
  excluded. Shipped as `FullTextPredicateInAggregateRuleId`.

* **`CHANGE_TRACKING` restrictions — Always Encrypted primary key leg
  shipped; legacy-LOB leg debunked, not shipped.** Oracle-confirmed (Docker,
  SQL Server 2022): `ALTER TABLE ... ENABLE CHANGE_TRACKING` against a table
  whose primary key includes an Always Encrypted column always fails (Msg
  22118), regardless of encryption type or enclave support — a catalog-only
  structural fact (primary key columns × Always Encrypted status are both
  DDL-time facts). Shipped as `ChangeTrackingEncryptedPrimaryKeyRuleId`. The
  "change tracking already enabled on a table carrying a legacy LOB column"
  half does **not** reproduce: `ALTER TABLE ... ENABLE CHANGE_TRACKING`
  (with or without `TRACK_COLUMNS_UPDATED = ON`) against a table with a
  `TEXT`/`NTEXT`/`IMAGE` column deploys cleanly, and DML against that column
  is tracked normally — the "real engine-emitted warning" the original item
  cited (`sys.messages` 7657/7661/7673) is scoped to *full-text* change
  tracking, an unrelated SQL Server feature that happens to share the
  "change tracking" name with the table-level `CHANGE_TRACKING` feature this
  item actually meant. Do not re-propose the LOB leg under this name.

* **Joined table catalog-provably contributing nothing — won't do, design
  question not a quick win.** Confirmed by inspection: the conservative
  multiplicity/null-extension proof (no projected columns/predicates/
  grouping/ordering referencing the join, plus FK/uniqueness/nullability
  proving the join can't change row count or introduce NULL-extension) is
  substantial engineering — a general-purpose proof engine, not a
  bounded oracle-testable restriction. Left for a future pass if the project
  wants to invest in that scale of static-analysis machinery.

* **Linked-server/cross-database reference cardinality estimate — won't do,
  the sharper "fixed exactly-1-row" claim is debunked.** Oracle-confirmed
  (Docker, `SILENTSCAN_LOOPBACK` loopback linked server, SQL Server 2022,
  `SET STATISTICS PROFILE`): a remote query through a linked server gets a
  real, data-dependent cardinality estimate when the provider can reach
  remote statistics — an unfiltered remote scan estimated exactly 500 rows
  (the real row count), and a filtered scan estimated 22.36 rows (≈√500, the
  engine's standard unknown-selectivity guess formula applied to a real base
  cardinality) — never a fixed 1. The linked-server/cross-database rule was removed as unbackable; a sharper "always exactly 1 row" claim
  would be wrong. Do not re-propose the fixed-1-row framing.

* **Linked-server predicate losing remote pushdown over a collation
  mismatch — real, oracle-confirmed, but out of scope: not statically
  decidable.** Built a throwaway linked server between the two local Docker
  SQL instances (same Docker network, no new infrastructure needed) and read
  real `SHOWPLAN_XML` output. Confirmed: a `WHERE` predicate comparing a
  linked-server character column to a same-collation value gets embedded
  directly in the query text sent to the remote server; a
  differently-collated comparison instead produces a remote query with no
  `WHERE` clause at all, plus a local `Filter` — the entire remote table
  gets pulled and filtered locally, a real, silent performance hazard. Not
  buildable as a SilentScan rule: the tool has no `CatalogTableKind` for a
  linked-server-referenced table and no way to acquire one — it never
  connects live and never has DDL for an external server, so a remote
  column's actual collation is not decidable from the scanned source or
  from this database's own catalog, the same boundary that already governs
  every other linked-server rule in this project. Do not re-propose this as
  buildable without also proposing a live-connection or user-supplied
  remote-schema mechanism, which doesn't exist today and is a materially
  different kind of feature than a static-analysis rule.

* **CLR aggregate `Terminate`/`Accumulate` deferred-resolution after `ALTER
  ASSEMBLY` — won't do, disproportionate setup cost for a rare pattern.**
  Verifying this needs a real compiled CLR aggregate binary (an
  `IBinarySerialize` implementation, `CREATE ASSEMBLY`, `CREATE AGGREGATE`,
  then an `ALTER ASSEMBLY` swap to a binary missing the bound method) shipped
  into the test suite - a materially different, heavier oracle-testing
  investment than every other item in this pass, for a pattern the item's
  own text already flags as rare (hand-authored CLR aggregates beyond none
  of the built-ins are uncommon). Left for a future pass if CLR-aggregate
  coverage becomes a priority.

* **`CREATE`/`ALTER XML SCHEMA COLLECTION` disallowed-type restrictions —
  shipped, real restriction is `NOTATION` (anywhere) and `ID`/`IDREF` (as an
  element's own type or an extension/restriction base), not a `SPARSE`/typed
  `xml` column shape.** The previous pass's probe was misdirected, per its
  own note. Oracle-confirmed (Docker): the inline XSD text's `NOTATION`
  type is rejected everywhere it appears (Msg 9337), and `ID`/`IDREF` (or a
  type derived from either) is rejected specifically as an `xs:element`'s
  own `type=` or an `xs:extension`/`xs:restriction`'s `base=` — but **not**
  as an `xs:attribute`'s `type=`, which is the ordinary, expected use of
  `ID`/`IDREF` in XSD and registers fine (Msg 6995 only for the
  element/extension/restriction case). Namespace-aware detection (any
  prefix bound to the XML Schema namespace, not just a literal `xs:`
  prefix). Shipped as `XmlSchemaCollectionDisallowedTypeRuleId` (two kinds).

* **CLR UDT catalog-metadata validity — won't do, disproportionate setup
  cost for a rare pattern.** Same category of blocker as the CLR aggregate
  item above: verifying UDT signature-interchangeability, method
  resolution, array-conversion compatibility, and operator support all need
  real compiled CLR UDT binaries shipped into the test suite, for a pattern
  (hand-authored CLR UDTs beyond the built-in spatial types) the item's own
  text already flags as rare. Left for a future pass.

* **`sp_cursoropen`/`sp_cursorexecute` literal scroll-option bitmask/paramdef
  restrictions — won't do, low value per the item's own framing.** Usually
  client-driver-generated rather than hand-authored T-SQL, so a low
  real-world hit rate for a static analyzer aimed at reviewed, checked-in
  code. Left unshipped; re-propose only if a real hand-authored occurrence
  surfaces.

* **PolyBase/Hadoop external-table column-type restrictions — duplicate of
  the already-shipped `ExternalTableUnsupportedColumnTypeRuleId` (see
  above), not a separate item.** This item and "External file-format/
  data-export partition column type restrictions" describe the same
  engine behavior (`CREATE EXTERNAL TABLE`'s PolyBase type gate). No new
  work needed.

* **`DROP EXTERNAL DATA SOURCE`/`DROP EXTERNAL FILE FORMAT` blocked by a
  dependent external table — won't do, infra-blocked in this environment.**
  `CREATE EXTERNAL DATA SOURCE`/`CREATE EXTERNAL FILE FORMAT` both deploy
  fine against a fake `HADOOP`-type location (confirmed, used throughout the
  `ExternalTableUnsupportedColumnTypeRuleId` oracle tests), but an actual
  `CREATE EXTERNAL TABLE` (any type, not just PolyBase's rejected-type set)
  always fails and rolls back entirely in this Docker environment - the
  PolyBase Java bridge needed to open a real Hadoop connection isn't
  attached (`105019: The Remote Java Bridge has not been attached yet`), and
  a native `BLOB_STORAGE`-type data source validates its URI at `CREATE
  EXTERNAL DATA SOURCE` time too (`105080`), so there is no data-source type
  that lets a table object actually persist against a fake location. Without
  a persisted external table object, `DROP EXTERNAL DATA SOURCE`/`DROP
  EXTERNAL FILE FORMAT` can never be tested against a real dependent-object
  block in this environment. Do not re-propose until a real reachable
  external storage endpoint (or a working PolyBase Hadoop/Java bridge) is
  available to probe against.

* **Ledger table `ALTER COLUMN`/`DROP COLUMN` restrictions — real
  restrictions confirmed, won't ship this pass; needs new LEDGER
  catalog modeling.** Further oracle work (beyond the previous pass's
  inconclusive probe) found real, distinct restrictions: `DROP COLUMN`
  naming one of the table's own ledger metadata columns (the
  auto-generated `TRANSACTION_ID`/`SEQUENCE_NUMBER` `GENERATED ALWAYS`
  columns SQL Server synthesizes for `WITH (LEDGER = ON)`) always fails
  (Msg 37502); `ALTER TABLE ALTER COLUMN` against a ledger table fails once
  the column carries immutable history data the change would need to
  modify (Msg 37391, not reproduced by an empty table - explains the
  previous pass's inconclusive result). Both are real and decidable, but
  the catalog has no concept of a ledger table today - `WITH (LEDGER = ON
  (...))` isn't parsed into hidden auto-generated columns, and there is no
  `IsLedgerTable`/ledger-column-kind fact anywhere in `CatalogTable`/
  `CatalogColumn`. Modeling that (table option parsing, synthesized hidden
  columns with default-or-overridden names, an `ALTER TABLE ALTER COLUMN`
  hook cross-referencing ledger-column-kind) is a real catalog extension,
  not a quick win. Left for a future pass.

* **`ScalarUdfInlineabilityScanner` coverage gap - shipped, via a working
  oracle-verification method.** The previous pass's `OBJECTPROPERTYEX(id,
  'IsInlineable')` probe returned `NULL` for both a trivial and a
  non-inlineable function and was abandoned as unusable. The working
  signal turned out to already exist in this codebase:
  `ScalarUdfVerifier`/`PlanXmlCapture` compiles a real invocation and
  checks the actual plan XML for a `<UserDefinedFunction>` element -
  present means the engine did not inline the call, absent means it did.
  Reusing that exact technique against real SQL Server: `@@ROWCOUNT`,
  `@@ERROR`, `@@NESTLEVEL`, and `@@PROCID` each block inlining (a plan
  with `<UserDefinedFunction>` every time), the same way the
  already-covered `@@DBTS` does - none of the four were in the scanner's
  blocker list. `@@IDENTITY`, `@@TRANCOUNT`, `@@SPID`, `@@OPTIONS`,
  `ERROR_NUMBER()`, and `CHECKSUM()` were also probed and confirmed to
  inline cleanly - not blockers, correctly left uncovered.
  `RAND()`/`NEWID()`/`RAISERROR`/temp-table access inside a scalar
  function are outright compile-time rejects (Msg 443/2772) regardless of
  inlining, so a function using any of them can never exist to be
  misclassified - not a scanner gap. Shipped by widening
  `ScalarUdfInlineabilityScanner`'s existing `GlobalVariableExpression`
  check from the single `@@DBTS` name to the five-name set.

* **`sql_variant`/`bit` comparability restrictions - killed, no distinct
  restriction exists beyond ordinary type incompatibility.** The type/predicate
  rewrite's coverage ledger carried an open item modeled on the shipped
  xml/json/legacy-large-object/spatial "operand not comparable" rule family:
  the hypothesis that `sql_variant` and `bit` might carry their own
  comparison restriction the same way those four types do. Oracle-checked
  (Docker, SQL Server): `bit` compares cleanly against `float`, `varchar`, and
  ordinary scalars with no restriction at all. `sql_variant` compares cleanly
  against nearly everything (including itself, `ORDER BY`, and mixed-type
  comparisons); the one failure found (`sql_variant` against `xml`/`image`,
  Msg 206 "Operand type clash") is the same general implicit-conversion
  incompatibility every unrelated type pair produces, not a distinct
  comparability class - unlike xml/json/legacy-lob/spatial, which fail even
  against themselves. No new rule family here; the existing "operand not
  comparable" rules already cover the real restriction class correctly as
  scoped.

* **ANSI-padding/trim per-type facet on `SqlType` - not modeled, no
  behavioral gap found.** The coverage ledger flagged a confirmed, trivial
  internal per-type ANSI-trim/padding capability check (true only when a
  specific facet bit is clear and the type is string/binary family) as a
  candidate `SqlType` facet. No `SqlType` consumer needs this distinction
  today - the shipped `AnsiPaddingOffColumnScanner`/`SetOptionScanner`
  (`ANSI_PADDING`/`ANSI_NULLS`-off findings) already cover the real,
  observable risk surface (`ANSI_PADDING OFF` silently trimming/altering
  stored values, blocking indexed features) from the session/database-option
  side, which is the side an author can actually control and get wrong; the
  per-type facet this row describes is a lower-level implementation detail
  the shipped rules don't need to re-derive. Not modeled; re-open only if a
  future rule needs to distinguish comparability/trimming behavior by type
  category specifically, not by session option.

* **Literal connection-default-collation assignment - not modeled, existing
  fallback already produces the correct outcome.** The real engine assigns
  the connection's default collation to every character literal with no
  explicit `COLLATE` clause at bind time. Checked every current consumer of
  `LiteralTypeResolver`/`ExpressionTypeInferencer` in this codebase: none
  thread an ambient default-collation value in, so a literal always resolves
  with `Collation: null` today. This does not currently cause a wrong
  verdict anywhere: `ExpressionTypeInferencer.DominantCollation`'s existing
  null-collation fallback already picks whichever side carries a real
  (column/explicit) collation over a literal's null one, which is the same
  practical outcome the engine's own coercibility ordering produces (a
  column or explicit `COLLATE` always outranks a literal's connection-default
  collation) for every rule that currently reasons about collation. Not
  modeled; would need a new ambient-collation parameter threaded through the
  entire literal-resolution call surface for no currently observable benefit.

* **Boolean (`AND`/`OR`/`NOT`) and assignment-expression type/nullability
  derivation - not modeled, no consumer.** Two related, confirmed-trivial
  engine mechanisms: boolean-expression nullability is pure three-valued-logic
  propagation (nullable if any operand nullable), and an assignment
  expression's result type is simply its left-hand side's own type, with no
  conversion node inserted at the assignment itself. Neither is modeled in
  `SqlType`/`ExpressionTypeInferencer`: nullability is tracked separately, at
  the `CatalogColumn`/`ColumnProvenance` level, not as a `SqlType` facet, and
  T-SQL `AND`/`OR`/`NOT` parse as ScriptDom's `BooleanExpression` hierarchy, a
  structurally separate tree from the `ScalarExpression` tree
  `ExpressionTypeInferencer` dispatches over - modeling either would mean
  adding a parallel boolean-expression resolver and a new nullability-carrying
  result type for facts nothing downstream currently consumes. Not modeled;
  re-open only alongside a rule that specifically needs boolean-expression
  nullability or assignment-expression typing.

* **Computed-column lineage exposing its own real underlying source
  columns - not modeled, checked for a concrete bug and found none.** The
  real engine's optimizer rewrites a reference to a dependent-index-eligible
  computed column into an explicit projection of its real source columns
  before further binding. SilentScan's own lineage
  (`ColumnProvenanceAnalysis.FindUnderlyingBaseColumns`) treats a computed
  column as a terminal base-column leaf rather than walking through to its
  defining expression's own source columns. Checked both real consumers
  (`TypedPredicateExtractor`'s expression-derived-predicate finding,
  `ModuleReachableObjectWalker`'s reachability walk) for a concrete wrong
  answer this gap would cause: neither is wrong today - a persisted computed
  column can itself carry a real index, so asking "is this column indexed"
  about the computed column's own name (what both consumers do) is the
  question that actually matters for their purpose, not "are its source
  columns indexed." No demonstrated bug; not modeled. Would need a new
  `CatalogColumn` field (the computed expression's own referenced source
  columns, populated at catalog-build time) plus a `ColumnProvenanceAnalysis`
  change to walk through it - real work, but speculative until a consumer
  that needs the distinction is identified.

* **Statement-wide scalar-UDF-inlining ceiling (100+ inlined subqueries in
  one statement disables inlining) - not modeled, no realistic corpus
  evidence.** Confirmed as a real, decidable, hard-coded threshold distinct
  from the shipped per-call inlineability blockers (`EXECUTE AS`, recursion,
  nesting depth, etc., in `ScalarUdfInlineabilityScanner`). Building it needs
  a new statement-wide mechanism: count every otherwise-inlineable scalar UDF
  invocation across an entire statement (not per function definition, which
  is what the shipped scanner analyzes) and flag when the count exceeds 100.
  No real T-SQL corpus evidence of any statement approaching this threshold
  was found or expected - a statement with 100+ distinct inlineable scalar
  UDF calls is an extreme, unrepresentative edge case. Not modeled; the
  plumbing cost (a new cross-call-site counting pass) isn't justified without
  a real corpus signal that any statement gets remotely close.

* **Query optimizer's internal "Normalize" transformation-rule stage - closed, no actionable gap.** This is
  the Cascades-style rule-based rewrite stage distinct from the
  predicate normalize/simplify pass the "Predicate
  survival" section above already audits. It covers three
  rewrites: a `GROUP BY` column elided via functional dependency, a constant
  key dropped from an `ORDER BY` under `TOP`, and adjacent window-function
  merging. All three are cost-based
  physical-plan-shape rewrites over an already-bound, already-normalized
  logical tree; none changes query result semantics, and none intersects any
  shipped rule's claim. No rescue candidate, no new finding opportunity.

* **Full Cascades exploration/implementation rule catalogue (~300 rules
  surveyed) - closed as a
  class, one exception already covered elsewhere.** These are the
  cost-based search rules that generate alternative *equivalent* logical/
  physical shapes for the optimizer to cost against each other - join
  commute/associate/exchange, semijoin/apply conversions, group-by
  push-below/pull-above-join placement, star-join and spatial-join
  strategies, remote/distributed query shaping, and similar. None of them
  eliminate or rewrite a predicate's own truth-condition the way the predicate
  normalize/simplify pass does - a rule that pushes
  an *additional*, engine-derived implied predicate down to enable an index
  path elsewhere (e.g. an implied `IS NOT NULL`) doesn't retroactively make
  the query's own predicate, as the user wrote it, sargable; it adds a
  separate condition the engine can additionally exploit, which is not what
  any shipped "this predicate forces a scan" claim is about. The sole rule
  in the entire catalogue that rewrites a predicate's own content -
  predicate
  normalization of a filter and its join-condition equivalent - is exactly the mechanism the "Predicate survival" section
  above already audits shape-by-shape (these two rules are just its
  call site during exploration, not a second, independent normalizer to
  re-audit). No further rescue candidate found across the class.

* **`JsonArrayAggMissingOrderRuleId` shipped - JSON_ARRAYAGG with no ORDER BY
  has no guaranteed element order, the same missing-order gap STRING_AGG and
  FOR XML PATH already have, but it orders itself differently and that
  difference is its own trap.** JSON_ARRAYAGG's own grammar
  (`jsonArrayAggBuiltInFunctionCall` in ScriptDom, distinct from the generic
  `FunctionCall` production) puts the ORDER BY inside the call's own argument
  list (`JSON_ARRAYAGG(col ORDER BY col)`, exposed on ScriptDom's
  `FunctionCall.JsonOrderByClause`) rather than a trailing `WITHIN GROUP
  (ORDER BY ...)` clause the way STRING_AGG does. Oracle-confirmed (Docker,
  SQL Server 2025): the engine accepts `JSON_ARRAYAGG(col) WITHIN GROUP
  (ORDER BY col)` - the STRING_AGG-shaped syntax someone would naturally
  reach for - with no error, and it has zero effect on the array's element
  order; only the in-argument-list form actually orders. A real, previously
  undocumented silent-failure shape, not just a missing-order gap. That
  `WITHIN GROUP` shape is not itself flaggable as "the clause you wrote does
  nothing": ScriptDom's `jsonArrayAggBuiltInFunctionCall` grammar has no
  `WITHIN GROUP` production at all, so a module containing that exact
  construct fails to parse (`Incorrect syntax near '('`) even though the
  connected engine accepts it - a client-parser gap this tool cannot see
  past, not a hard-error-scope exclusion. The shipped rule only covers the
  fully-parseable "no order specified anywhere" shape
  (`JsonOrderByClause is null`), the same shape `StringAggMissingOrderRuleId`
  already covers for STRING_AGG.

* **`JsonObjectDuplicateKeyRuleId` shipped - JSON_OBJECT with the same
  literal key written twice is a real, previously undocumented silent-loss
  shape.** Oracle-confirmed (Docker, SQL Server 2025): `JSON_OBJECT('a':1,
  'a':2)` is accepted with no error and produces `{"a":1,"a":2}` - the
  engine performs no uniqueness check on JSON_OBJECT's own key list, and
  both keys survive unchanged in the JSON text. The actual data loss shows
  up one step later: `JSON_VALUE(doc, '$.a')` against that same JSON always
  resolves to the *first* occurrence (`1`), silently discarding every later
  value written under the repeated key - confirmed the resolution order is
  first-wins, not last-wins, which is the opposite of what "later pair
  overrides an earlier one" intuition would predict. `OPENJSON`'s default
  row-per-key schema does return both rows (it is not deduplicating), so the
  loss is specific to single-value lookup (`JSON_VALUE` and any `OPENJSON
  ... WITH` column path resolving the same way), not a property of the JSON
  document itself. Key comparison is ordinal/case-sensitive - `JSON_OBJECT
  ('a':1, 'A':2)` produces two independently addressable keys, confirmed via
  `JSON_VALUE(doc, '$.A')` returning `2` - so the rule only flags an exact,
  same-case literal match. `JSON_OBJECT` parses via ScriptDom's own
  `jsonObjectBuiltInFunctionCall` grammar (`FunctionCall.JsonParameters`, a
  `List<JsonKeyValue>` with `JsonKeyName`/`JsonValue` each a
  `ScalarExpression`), so the rule only fires when `JsonKeyName` is a
  `StringLiteral` on both sides of the match - a variable, parameter, or
  computed key is skipped as not statically decidable, the same boundary
  every other literal-comparison rule in this project already draws.

* **`RegexpReplaceDollarBackreferenceRuleId` shipped - REGEXP_REPLACE's `$N`
  backreference syntax silently does nothing, a real trap for anyone porting
  regex logic from .NET/JS/Perl conventions.** REGEXP_REPLACE's replacement
  string substitutes a captured group using a backslash-digit token (`\1`,
  `\2`, ...) - oracle-confirmed (SQL Server 2025, Docker) with a large
  (200,000-row, `MAXDOP 8`) parallel-execution check that the substitution is
  correct and order-preserving at scale. `$` carries no meaning at all in the
  replacement string: `REGEXP_REPLACE('abc123def', '([a-z]+)([0-9]+)',
  '$2-$1')` returns `'$2-$1def'` unchanged with no error, while the
  backslash form (`'\2-\1'`) correctly returns `'123-abcdef'`. `$`-digit is
  the backreference convention in .NET `Regex.Replace`, JavaScript, and most
  other regex flavors, making this an easy, silent port-over mistake. The exact `$N` inertness was
  established by oracle probing.
  The scanner counts real capturing groups in the pattern (skipping
  `(?:...)` non-capturing groups and parens inside a character class,
  including the leading-`]`-is-literal RE2 rule - all oracle-confirmed) and
  only fires a `$N` token whose `N` is within that count, to avoid flagging
  a coincidental literal dollar amount when the pattern has no group a `$N`
  could plausibly mean.

* **`RegexpDefaultCaseSensitiveOnCiColumnRuleId` shipped - the entire
  REGEXP_* family ignores the operand's collation for case sensitivity,
  always matching case-sensitively unless an explicit `'i'` match_type flag
  is passed.** Oracle-confirmed (SQL Server 2025, Docker) against a table
  column using the database's own default collation
  (`SQL_Latin1_General_CP1_CI_AS`, the common CI default): `v = 'abc'`
  matches both `'ABC'` and `'abc'` (collation-consistent), but
  `REGEXP_LIKE(v, 'abc')` with no `match_type` argument matches only the
  literal-case `'abc'` row - no error, just fewer rows. The same divergence
  holds for `REGEXP_COUNT`, `REGEXP_REPLACE`, and `REGEXP_SUBSTR`, and for
  plain string literals under the database's own default collation with no
  `COLLATE` anywhere in the statement. A case-sensitive column shows no
  divergence (`REGEXP_LIKE` and `=` agree), confirming the gap is specific
  to CI collations. `match_type` flag resolution is last-c/i-wins, not
  first-wins or "any 'i' present": `'ci'` (ends in `i`) matches
  case-insensitively, `'ic'` (ends in `c`) does not - oracle-confirmed with
  several orderings/combinations including `'iic'`, `'cci'`, and `'sim'`.
  The
  default-case-sensitivity fact and the last-flag-wins resolution rule were
  both established by oracle probing. The scanner only fires when the
  subject is a column resolved via the catalog with a known
  case-insensitive collation (`Collation.IsCaseSensitive == false`) and the
  literal pattern contains at least one letter (a pattern with none can
  never be affected by case) - a non-literal `match_type` argument is
  skipped rather than assumed absent, since it could still resolve to `'i'`
  at runtime. The same default-case-sensitivity gap oracle-confirmed for the
  table-valued forms `REGEXP_MATCHES` and `REGEXP_SPLIT_TO_TABLE` (used in a
  `FROM`/`CROSS APPLY` clause) - both parse as `GlobalFunctionTableReference`
  in ScriptDom, not the `SchemaObjectFunctionTableReference` other built-in
  TVF scanners in this codebase (`TvfFenceScanner`, `ScalarUdfScanner`) key
  off, since they're schema-less built-ins rather than catalog-registered
  functions; confirmed via a throwaway ScriptDom AST dump rather than
  guessed. `ModuleWalker` had no hook for `RegexpLikePredicate` (a
  dedicated ScriptDom node the existing `NonSargablePredicateScanner`
  already reached only through its own private traversal) - added
  `IModuleRule.OnEnterRegexpLikePredicate`/`ModuleWalker`'s matching
  `ExplicitVisit` following the exact same dispatch pattern as
  `OnEnterFunctionCall`, reusable by any future rule that needs to react to
  the predicate form directly instead of the function-call forms.

* **`RegexpAccentInsensitiveColumnRuleId` shipped - a sibling of
  `RegexpDefaultCaseSensitiveOnCiColumnRuleId`, but for accent-insensitive
  (`_AI`) collations, where the gap has no fix.** Oracle-confirmed (SQL
  Server 2025, Docker) against a column collated
  `SQL_Latin1_General_CP1_CI_AI`: `v = 'cafe'` matches a stored `'café'`
  row (accent folding, as `_AI` promises), but `REGEXP_LIKE(v, 'cafe')`
  never matches it - and unlike the case-sensitivity gap, no `match_type`
  value fixes this. The full flag set is exactly `{c, i, s, m}` (verified
  by oracle-triggering `Msg 19303` "Only {c,i,s,m} flags are valid" against
  every other letter) - none of the four covers accent folding, so this is
  a permanent capability gap, not a missing-argument mistake. Fix guidance
  is therefore "use =/LIKE instead" rather than "pass a flag", a materially
  different remediation from the sibling rule - flagged to the user as an
  explicit fork before building, since it changes what an actionable
  finding even means here. Shares the same `Inspect`/`OnEnterFromClause`/
  `GlobalFunctionTableReference` traversal shape as
  `RegexpDefaultCaseSensitiveOnCiColumnRuleId` (duplicated rather than
  factored out, matching this codebase's existing one-scanner-per-rule
  convention over cross-rule sharing) but fires unconditionally on an
  `IsAccentInsensitive` collation regardless of any `match_type` argument,
  since none can suppress it.

* **DECIMAL-to-DECIMAL narrowing with fewer integer digits in the target - killed,
  a loud error.** Assigning a `DECIMAL(5,2)` value that does not fit a `DECIMAL(4,2)`
  target raises Msg 8115 (arithmetic overflow) in a variable assignment, so it
  is a hard error the engine already reports, not a silent loss. Only a scale
  difference (digits rounded away without an error) is in scope, and
  `NumericFamilyNarrowing` already covers it.
* **Writing a longer value into a shorter table column is an error, not a silent
  loss; only a shorter variable or parameter truncates silently.** `length-truncation`
  therefore fires for variable and parameter targets only.

* **`CONVERT` with a style that reads a variable or a column loses the seek on every conversion
  that otherwise seeks.** On SQL Server 2022 and 2025, `CONVERT(bigint, int_col, @s)`,
  `CONVERT(decimal(12,2), decimal_col, @s)`, `CONVERT(datetime2(7), datetime2_col, @s)` and
  `CONVERT(datetime, date_col, @s)` scan, while the same calls with a literal style, and with a style
  built only from constants (`100 + 21`, `ABS(121)`, `CAST(121 AS INT)`), seek. The scanner treats a
  style as non-literal only when it contains a variable or a column reference.
* **An `UPDATE ... FROM` whose source is a derived table or a CTE over one base table keeps one
  arbitrary matching row when the join columns are not unique in that table.** Same result on both
  servers for the derived-table and CTE forms. The source must be a plain select of columns (no
  `GROUP BY`, `DISTINCT`, `TOP`, `HAVING`, window, offset, join or column list); an inner equality
  on a column pins it like an outer one. `APPLY` sources and an updatable-CTE target are not
  reported.
* **`IGNORE_DUP_KEY` drops rows silently for `INSERT ... SELECT` and `INSERT ... EXEC`, not only
  multi-row `VALUES`.** The rule stays silent when the insert has an `OUTPUT` clause, when the
  `SELECT` has no `FROM`, when it filters with `NOT`, `NOT IN`, `IS NULL`, `EXCEPT` or `INTERSECT`,
  and keeps the existing `@@ROWCOUNT` suppression. Single-row `VALUES` stays silent.
* **A CTE column built from `NEWID()`, `CRYPT_GEN_RANDOM()` or `RAND()` with no argument takes a
  new value in every reference.** A self-join on it matches nothing on both servers (and a
  deterministic CTE, or a random column that is not read, matches every row). The multi-referenced
  CTE finding adds this warning when the column is aliased and read in two or more places.
* **`SELECT @v = @v + x` over a join forces a serial plan.** The statement reports a non-parallel
  reason for the variable write-back on both servers, including `@v = @v + SUM(x)`; assigning the
  aggregate to a second variable and adding afterwards, or not reading the variable in its own
  assignment, removes it. The rule requires a join in the `FROM` and stays silent under
  `OPTION (MAXDOP 1)`. Paired oracle runs use `ENABLE_PARALLEL_PLAN_PREFERENCE` to show the
  rewritten form can go parallel, so the rule needs compatibility level 130 or higher.
* **`ENCRYPTBYKEY` makes a query serial** like the other non-parallelizable intrinsics, while
  `DECRYPTBYKEY` does not (checked in a plan on both servers).
* **`WHERE col IS NOT DISTINCT FROM <non-null literal>` on the null-supplying side of an outer
  join turns it into an inner join**, like `col = <literal>` does (plan and result checked on both
  servers); with a variable it stays silent because the variable can be NULL, and `IS DISTINCT
  FROM` keeps the unmatched rows. A strict function around the column (`UPPER`, `LEN`, `ABS`, ...)
  also rejects the unmatched rows, but the rule keeps declining those wrappers.
* **`LIKE` with the set `[^]` loses rows through an index seek.** `[^]` (a caret and nothing
  before the closing bracket, with no later `]` in the pattern) matches any one character in a scan,
  but the seek range is built from the literal text up to the caret: `V LIKE 'a[^]'` returned 1
  row through the default plan and 6 through `FORCESCAN`, and `'[^]'` 0 against 2, with the same
  numbers on both servers for a Windows, a SQL, a binary, an `NVARCHAR` and a UTF-8 column. The
  patterns `a[^]b`, `a[^]%`, `a[^]_`, `[^]_` and `ab[^]` differ the same way; `a[^]]`, `[^]a]%`
  (a negated set holding `]` and `a`), `a[^a]` and `a[]]` do not. A pattern that starts with
  `[^]%` lost rows on a 15-row table and not on a 3000-row one (the plan decides), and stays
  unreported. The rule needs an index with the column as a key, a literal pattern, no
  `ESCAPE`, no `NOT LIKE`, no scan hint, and no other condition or check constraint on the
  column. The paired oracle compares `INDEX(0)` against `FORCESEEK`.
* **A varchar column under `SQL_Latin1_General_CP437_BIN` or `CP850_BIN` keeps an index seek
  against an `nvarchar` value.** Checked on both servers with twelve collations: those two, the
  Windows collations tried (`Latin1_General_CI_AS`, `_BIN`, `_BIN2`) seek through a computed
  range, while the other SQL collations (including `CP437_BIN2` and `CP850_BIN2`) scan. The
  comparison matrix has no row for the two binary SQL collations, so the lookup no longer falls
  back to the SQL-family result for a name ending in `_BIN`, and the scan-forced verdict is not
  reported for them.
* **A `LEFT` or `RIGHT` join through a trusted foreign key on `NOT NULL` columns, on exactly the
  key columns, is not reported as collapsing to an inner join.** Every preserved row has a match,
  so a `WHERE` that rejects NULL on the other side drops nothing (counts equal on both servers). A
  nullable key column, a `NOCHECK` key (an orphan row was dropped), an extra `ON` condition, or a
  preserved table that is itself null-supplied keep the finding.
* **Rows before a `@@ROWCOUNT` guard in a trigger.** `DECLARE @t TABLE` and `DECLARE c CURSOR` leave
  `@@ROWCOUNT` unchanged (3 and 6 after the preceding inserts), like a bare `DECLARE @x INT`,
  while `DECLARE @x INT = 5` resets it to 1; the trigger rule now accepts the first two before the
  guard.
* **A `CATCH` that returns a non-zero status is not swallowing the `TRUNCATE` failure.** With
  the `TRUNCATE` failing on a referenced table (error 4712), `CATCH RETURN 1` and `RETURN -1`
  give the caller 1 and -1, and a bare `RETURN;` gives the error status -6, while `PRINT` and `RETURN 0` give 0 and keep the finding.
* **`LIKE '%x' ESCAPE '\'` and `LIKE '_x' ESCAPE '\'` scan, `LIKE '\%x' ESCAPE '\'`, `'5%' ESCAPE
  '\'`, `'#%x' ESCAPE '#'` and `'%x' ESCAPE '%'` seek.** The leading-wildcard rule now also reports a
  literal pattern whose first character is an unescaped `%` or `_` when the `ESCAPE` clause is a
  single-character literal.
* **An integer quotient assigned to a fractional target is cut before the assignment.** On both
  servers `DECLARE @r DECIMAL(9, 2) = @a / @b`, `SET @r = @a / @b` for a DECIMAL with a scale,
  FLOAT or MONEY variable, and `UPDATE t SET d = a / b` for such a column give `3.00` (or `3`)
  for 7 and 2, where `a * 1.0 / b` gives `3.50`. The integer-division rule reports these
  assignments like the CAST and CONVERT forms; INSERT targets and procedure parameters are not
  tracked.
* **Two single-column foreign keys that share a name in different schemas are not one composite key.**
  Constraint names are unique only within a schema, so the composite-key rebuild groups the key
  columns by owning table and name. Before, a join along one key was reported as covering only
  part of a composite key fabricated from both.
* **A `KEYSET` or `DYNAMIC` cursor over `DISTINCT`, `GROUP BY`, `HAVING`, an aggregate or window
  function in the select list, or a set operator is created as a `STATIC` read-only snapshot.**
  `sp_describe_cursor` reports model 1 (static) and concurrency 1 (read-only) on both servers; the
  same holds for a `KEYSET` cursor over a single heap with no unique index. A `KEYSET` cursor over
  a primary key or a unique index stays keyset, as does one whose aggregate sits in a scalar
  subquery, and `DYNAMIC` over a heap stays dynamic. The rule `silentscan/query/cursor-model-downgraded`
  reports the first group; CTE-based cursors and joins are left silent.
* **A database-scoped `MAXDOP` of 1 makes the forced-serial findings vacuous** (the plan reason is
  `MaxDOPSetToOne` for every statement, while a statement hint of `MAXDOP 4` goes back to the
  intrinsic reason). The catalog reads the scoped value and the scanner treats such a database like
  a statement limited to one degree, except for statements that carry their own `MAXDOP` hint.
* **`SESSION_CONTEXT` makes a query serial only below compatibility level 150.** A query reading
  it in a `WHERE` over a join reports the non-parallelizable-intrinsic reason at levels 110 to 140
  and plans parallel from 150 on, on both servers. The finding needs the database compatibility
  level, and a `USE HINT('QUERY_OPTIMIZER_COMPATIBILITY_LEVEL_n')` on the statement replaces it
  for that statement. Every other intrinsic in the list gave the same plan at all six levels
  probed (110, 130, 140, 150, 160, 170).
* **A CHECK constraint declared `NOT FOR REPLICATION` stays untrusted after `WITH CHECK CHECK
  CONSTRAINT`.** The finding stays, and its advice is to remove `NOT FOR REPLICATION`.
* **`LIKE '%' + @p`, `LIKE '_' + @p` and `LIKE CONCAT('%', @p)` read the whole index like a
  literal leading wildcard** (56 pages against 3 for a prefix on both servers). A pattern that
  starts with the variable, or with a literal prefix, still seeks.
* **A `CASE` branch under a comparison of two integer literals that is false is removed by the
  engine, so a column read only there causes no key lookup.** `CASE WHEN 1 = 0 THEN c END` and
  `CASE WHEN 2 < 1 THEN c END` plan without a lookup; a true condition, an `ELSE` that reads the
  column, a column also selected elsewhere, and a column-based condition keep the lookup.
* **`SELECT IDENTITY(...) INTO` is not reported as serial.** The plans with and without
  `IDENTITY` looked the same in temp-table probes, so the claim was not reproduced.
* **Declined for a missing precise rule:** `AVG` operands in the decimal scale cut (the result scale
  depends on a count the schema does not know), `CHOOSE`/`RAND` shapes with a variable index,
  `UNION` branch merges, and `TOP ... ORDER BY NEWID()` inside a multi-referenced CTE (the
  difference between references is probabilistic).

* **A FOREIGN KEY that is not trusted keeps a redundant join to its parent.** Oracle-confirmed on
  SQL Server 2022 and 2025: for `SELECT Id FROM dbo.Child JOIN dbo.Parent ON PK = K` the plan reads
  only the child when the key is trusted, and also reads the parent when the key was added
  `WITH NOCHECK`, is disabled, or is declared `NOT FOR REPLICATION` (never trusted, even after
  `WITH CHECK CHECK CONSTRAINT`). `silentscan/catalog/untrusted-foreign-key` reports an enabled key
  with `sys.foreign_keys.is_not_trusted = 1`; a disabled key is left to the disabled-constraint
  reading, as for CHECK constraints.

* **`SELECT IDENTITY(...) INTO` over a join runs the identity compute and the insert serially.**
  Real plans on SQL Server 2022 and 2025: the Compute Scalar and the Table Insert sit in a serial
  zone above the Gather Streams, while `SELECT ... INTO` without `IDENTITY()`, or with
  `ROW_NUMBER()`, inserts inside the parallel zone. `silentscan/forced-serial/identity-into-serial-insert`
  needs a join in the `FROM` (a single-table scan is a trivial plan and is serial either way), and
  stays silent under `OPTION (MAXDOP 1)`. Paired oracle runs use `ENABLE_PARALLEL_PLAN_PREFERENCE`,
  so the rule needs compatibility level 130 or higher.

* **The variable write-back serial plan covers compound assignment and cross-variable reads.** On
  both servers `SELECT @v += x ...`, `SELECT @a = x, @b = @a + y ...` (in either order), a CASE
  that reads the variable it assigns and `@v += SUM(x)` over a join all carry
  `NonParallelPlanReason = UpdatingWritebackVariable`; a read in the `WHERE` clause or inside a
  scalar subquery does not, and the rule no longer reports those subquery reads.

* **No finding for filters above `UNION ALL`, `DISTINCT` or a view with `TOP`.** The engine moves
  filters through the first two by itself, and moving one below `TOP` would change the result.

* **No finding for join strategy choices.** A join without an equality key can only run as nested
  loops, but range joins are written that way on purpose, and which side is probed by index is a
  cost choice that the SQL and schema do not decide. The exception that ships is an equality written
  only as an OR arm beside an `IS NULL` test, where the author meant a key and the engine finds none.

* **No finding for XML paths a selective XML index does not include.** Choosing which paths to
  index is index design, not a consequence of how the query is written.
