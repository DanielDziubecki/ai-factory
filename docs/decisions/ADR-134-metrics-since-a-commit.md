# ADR-134 Metrics compare the time since a factory commit with as long before it

Status: accepted (2026-12-21)

Context: every event records the factory commit it ran on (`factory_sha`, ADR-041), but
`factory metrics` only compared the last N days with the N days before. After ADR-130 and ADR-131
shipped, there was no way to tell whether they helped. Seven-day windows mixed days before and after
the change, and nothing counted the rejected answers those ADRs target. overment/limen asks the same
question of each build ("Did the change help?").

Decision:
- `factory metrics --since-commit SHA` (7 to 40 hex digits) starts the window at the first event that
  names that commit as `factory_sha`, and ends it now. "Before" is a window as long, right before it.
  `--since TIME` takes the time itself. Without either, the windows are N days, as before.
- `Metrics.FirstRunOn` finds that time; `Metrics.Build` takes the optional split.
- A new number, `rejected_answers`: of the window's stage runs, the share whose first answer the schema
  rejected (the `rejected` field, ADR-132). The panel charts it like the other shares; lower is better.

Consequences:
- A change to the factory can be judged on the same numbers as the rest: first-pass rates, reruns,
  failed runs, Daniel's waits and rejected answers.
- `rejected_answers` reads 0% before 2026-12-21, when the field started. Compare only windows after
  that.
- A short window has small samples. Every number shows its `n`.
