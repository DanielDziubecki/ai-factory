# ADR-140 A held PR's reason names its cause, not its files

Status: accepted (2026-12-22)

Context: a PR held for its risk listed every changed file with its rule, in the diff's order. The panel shows the
first 160 characters. Of the 19 holds until 2026-12-22 whose reason began with `risk:high`, only 8 showed there what
made the PR high. job-radar PR 202 showed three mockup files; the cause was the sign-in code and the size.

Decision:
- `RiskResult.Causes` lists only what gave the PR its tier: each rule's own `reason` from risk-rules.yml once, with how
  many files it matched. It holds no path, so it works for any product and quotes no text from the PR.
- The hold's reason is `risk:high because of <causes>`. The event, the panel and the push use it.
- The list of every file and rule stays in the gate's comment on the issue.

Consequences: the tier, the brakes and what merges don't change. Events recorded before this keep the long reason.
