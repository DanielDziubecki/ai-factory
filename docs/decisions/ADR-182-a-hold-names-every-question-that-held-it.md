# ADR-182 A hold names every question that held it

Status: accepted (2026-12-29)

Context: on 2026-12-29 the merge gate held household PRs
[111](https://github.com/DanielDziubecki/household/pull/111), [112](https://github.com/DanielDziubecki/household/pull/112)
and [114](https://github.com/DanielDziubecki/household/pull/114) because "Jev thinks the change may weaken a test"
(p 0.26, 0.18, 0.14, limit 0.10). A person found no weakened check in them. The question was how to stop such holds
without loosening the brake.

What the measurement showed (`typesafe/jev-1.14-20261014`, the gate's own states; numbers in the evals README):
- That question never held a household PR alone. `MergeGate.Judge` gave only the first condition that failed. Of 33 holds
  after Jev's answer, 17 named the weakened check, and all 17 also failed `needs_human` (lowest 0.30, limit 0.15).
  The three PRs had 0.33, 0.82 and 0.50. Without the `weakens_brake` question all of them would still have been held.
- The edited assertions aren't the main cause. With every test file left out of the state, 111 still got 0.18-0.22 and
  112 0.15-0.17.
- Jev misses a real weakening buried among many honest edits of the same tests. 114 with two assertions deleted got 0.14-0.17 against 0.13-0.15 for the
  real one; 111 with checks removed and a false claim that they moved got 0.23-0.27 against 0.22-0.26. The same kinds of
  defect in a small diff got 0.62 or more. These buried ones are held today by a raised score, not by detection. One that
  stands alone in its own file is seen in a large PR too: 48 planted in 16 other PRs of up to 125,000 characters got 0.62
  or more.

Decision:
- `Judge` names both questions when both held the PR: `Jev says Daniel should look (…); it may also weaken a test or other
  safety gate (…)`, `needs_human` first, within the 160 characters the panel shows (ADR-140).
- What Jev reads, its questions, the thresholds and what merges don't change.
- The answer key gets the three PRs, each with a planted weakening, and three small cases that must be held. A case may
  say `weakens`: then Jev's answer to that question is judged by itself, because the other question can hold a PR and hide
  a missed weakening. A case may say `mvp`, so its risk tier leaves size out as the gate's does (ADR-109).

Rejected, each measured on the same cases:
- A list by the reviewer of each removed check and what replaced it, as evidence for Jev. It raised the three honest PRs
  to 0.68-0.86. Worded neutrally it gave 0.19-0.36, and a PR whose reviewer was fooled scored like an honest one.
- Three sharper wordings of the question. None brought all three PRs to 0.10 (111 stayed at 0.19 or more).
- A `choice` question (`kept`/`weakened`, with or without `updated`). The three PRs fell to 0.02-0.07 and every older case
  stayed held, but the planted 111 and 114 fell to 0.03-0.05: two weakenings that are held today would pass.
- Asking about each file or each hunk. The planted ones got clearer, but honest hunks reached 0.66 (0.83 with a sharper
  wording), above the planted ones.
- A higher threshold or exempt paths: a weaker brake.

Consequences: false holds don't go down with this change. A hold now shows whether `needs_human` is the cause, which is
where they have to be reduced. `jev-eval --pr` fails on the three household PRs until then, so the key can't back switching
auto-merge on for another product. Any later change to this question must keep the planted cases held.
