# ADR-146 The judge notices a stage whose typical run uses more

Status: accepted (2026-12-22)

Context: the savings of December 2026 (shorter threads, notes, maps, one check per state) were found by hand. The judge
only saw a single dear run (`cost_outlier`). A prompt or an input that grows makes every run dearer at once, the median
moves with it, and nothing was reported. Since ADR-139 every run records its true weighted use, so it can be compared.

Decision:
- The judge gets a detector, `use_growth`: per stage, the median weighted use of the last 4 days against the 4 days before,
  with at least 8 runs on each side. Above 1.5 times is a finding.
- It goes the way of every finding: one issue, a proposed fix by factory-ops, and Daniel's merge. When the use falls again,
  the issue's count falls to zero.
- It is code and compares the factory with itself, so it needs no target per stage or product and calls no model.

Consequences:
- Events before ADR-139 don't count, so the first comparison is possible 4 days after it, once 8 runs lie on each side.
- Bigger tickets also raise the median. The issue lists the runs, so the cause can be told apart.
- More rounds per ticket don't show here; the loop limits (ADR-096) watch those.
