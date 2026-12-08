# SilentScan detection checklist

Open work and the decisions that close it. The research behind it — anti-pattern
space, incumbent survey, measured engine facts, calibrated thresholds, killed
candidates — is in `detection-reference.md`. Every shipped rule is in
`rules.html`.

A shipped item's entry is deleted, not annotated. Only two things outlive an
item: a fact that can't be re-derived from the code, and a decision that
would otherwise be re-proposed — both move to `detection-reference.md`'s
Settled section.

Competitor tools are referred to generically; real identities are in
`vendor/tool-references.md` (gitignored).

---

## Open work

### Precision

`RulePrecisionLedger` records the labelled sample of each measured rule. Every finding is
reported; its confidence label is information, not a filter. Re-measure a rule after
changing it and update its entry.

A finding is a false positive only when the code or schema rules the claimed effect out.
Table size and the values stored today never make a finding false: data grows, so a
consequence the code allows counts as true.

False-positive shapes not yet confirmed removed:
- expression-derived-column: a sargable predicate on another column drives the access.
- unresolved-transaction: a reported exit that cannot leave the transaction open.

### Detections

- CASE/COALESCE/IIF type-merge: nullability isn't modeled on SqlType at all
  (the real engine merges a not-nullable flag across CASE branches into the
  result type), but no current rule consumes SqlType nullability — revisit
  only if a rule needs it, don't add speculatively.
- power-result-truncated: a `DECIMAL` base with decimal places that is a variable or column is
  not reported, because whether digits are lost depends on the value. Decide whether a loss the
  declared types allow is enough to report.

---

## Out of scope

Production-only signals — the one real exclusion under CLAUDE.md's scope rule.
Parameter sniffing depends on the runtime data distribution and on which value
first compiled the plan; runtime-only signals (spills, memory grants, execution
frequency, stale statistics, plan-cache duplication, row-estimate mismatch)
don't exist until a query runs. The static risk factors for sniffing ship as
their own findings.

---

## For every new stream

Thresholds are calibrated against the real measured distribution, never copied
from convention. Record the calibration in `detection-reference.md`
Appendix 10.

Before writing (or re-auditing) a rule whose rationale depends on a session
setting, a keyword list, a data-type set, or a fixed option enum: find the
engine's own closed enumeration for it - a ScriptDom enum, a live catalog/DMV
(`sys.dm_os_performance_counters`, `sys.configurations`,
`sys.database_scoped_configurations`), or an internal engine table -
and diff every member against the rule's actual coverage. Free-text sources
(`sys.messages`) don't work for this: there's no reliable way to rank them by
relevance, so don't try. Oracle-verify every surviving candidate before
trusting it - a structurally-missing case is not yet a confirmed gap.
