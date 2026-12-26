# Spike #293: Why did the spec critic run out of rounds?

**Recommendation:** gather the journal and the exact spec revisions and critiques
before changing the loop. The three historical excerpts mention prior findings,
but none proves what the intervening spec said or why the finding stayed open.
The current-main journal comparison is **unavailable**, not zero. This spike
adds only this document; it changes no runtime, prompts, budgets or loop policy.

## What the judge counted (AC1)

[Issue #293](https://github.com/DanielDziubecki/ai-factory/issues/293) reported 11
`spec_critic` `rounds_out` moves, all shown on job-radar on December 19–20. The
`rounds-out:spec_critic` fingerprint itself is **stage-wide**, not scoped to
job-radar, a factory commit, or distinct issues. [`Detectors.Find` and
`RoundsOuts`](../../src/Factory.Core/Friction/Detectors.cs) discard journaled
waits and judge bookkeeping, restrict the detector's input to **(now − 7 days,
now]**, then group `rounds_out` outcomes by stage. The configured threshold is
**at least 3** (`factory/config/friction.yml`). The signal is a count, not a
share of verdicts and not a diagnosis. The displayed finding excerpts summarize
severity counts and at most one top finding's text (`HumanBrief.Findings` and
`Detectors.ToEvidence`); they are not spec diffs or full critiques.

[`IssueStage.Decide` / `DecideMove` and `ApplyAsync`](../../src/Factory.Core/Stages/IssueStage.cs)
handle the loop separately. A refiner `done` moves `refining` → `critique`.
Approval moves to `ready` without applying the loop bound. For a `changes`
verdict the round is **1 + prior `critique` → `refining` moves for the same repo
and issue since its last move out of `needs-human`** (or all recorded history if
no such exit), per [`EventReader.MovesSinceHuman`](../../src/Factory.Core/Notify/EventReader.cs).
Model retries alone do not add rounds. Below `loops.spec_rounds: 3`, `changes`
goes back to `refining`. At the limit:

- **No blocker:** record `rounds_out`, by `system`, from `critique` to `ready`.
  The findings go into a follow-up (ADR-053). If the issue is already a
  follow-up, the findings stay in the comment and no new follow-up is opened.
- **Blocker:** record `escalate` to `needs-human` with `flag:budget-exceeded`.
  In an MVP, a blocker on exactly round 3 gets one more `changes` → `refining`
  move instead (ADR-113); a blocker still present on round 4 escalates.

The executor posts the critique before changing the status label and records the
move after the label edit. A critique headed `changes requested` can therefore
accompany a terminal `rounds_out` move; these are not two verdict moves. A comment
alone is not evidence that the move was recorded.

## Historical comparison: job-radar (AC2)

These are the oldest three cases in #293 with finding excerpts, not a random
sample of the 11. The source here is the issue snapshot supplied to the spike;
original comments, the VPS journal and traces were not available. Each row
lists the evidence in loop order, ending with the reported move. It does not
assert how many earlier rounds occurred. Times are UTC in 2026.

| Issue | Earlier spec → critique → move | Terminal reviewed spec → critique | Terminal move reported by #293 | Finding across revision |
| --- | --- | --- | --- | --- |
| [#118](https://github.com/DanielDziubecki/job-radar/issues/118) | Spec revisions, findings, verdicts and moves unverified. | Spec revision and posted verdict unverified. Excerpt: 1 major, 2 minor. The critic said a prior Cloud contract finding remained open: AC1 sent the score before the rating request ended. | Dec 20 10:21, `rounds_out`, `01a292f8-2bda-79d1-8ce3-9d2de1010ef9` | Cloud contract: **unverified**; no earlier finding or AC1 revision to compare. |
| [#136](https://github.com/DanielDziubecki/job-radar/issues/136) | Spec revisions, findings, verdicts and moves unverified. | Spec revision and posted verdict unverified. Excerpt: 2 major, 2 minor. The quoted major says AC15 still omitted restart gates in `docs/DATABASE.md`. The other major's text is missing. | Dec 20 11:03, `rounds_out`, `01a2931f-675c-7bab-984b-12f69d7f7bb8` | Restart gates and undisclosed second major: **unverified**; no earlier finding or AC15 revision to compare. |
| [#116](https://github.com/DanielDziubecki/job-radar/issues/116) | Spec revisions, findings, verdicts and moves unverified. | Spec revision and posted verdict unverified. Excerpt: 1 major, 3 minor. The critic called a prior budget finding partly resolved and pointed to AC16's inputs for pricing offer embeddings. | Dec 20 15:44, `rounds_out`, `01a29420-61db-7743-aa1f-630ab7100095` | Embedding budget: **unverified**; the excerpt is not evidence of which AC16 text changed or what was left open. |

All three move traces are blank in #293. On the reviewed code, `rounds_out`
would follow `changes` on this path, but the table does not substitute that rule
for the missing historical critique or its input. Earlier blockers/majors, the
revision that should have addressed them, and possible disagreements or newly
raised findings remain unverified. These cases do not show how often any cause
occurred across all 11 moves.

## Current-main comparison (AC3)

- **Factory main SHA under review:** `dedca1333d369bb41dec039626f531877fec001c`
  (`refs/remotes/origin/main` at spike start, also the clean worktree base; not
  the spike commit, the older local `main` ref, or job-radar's checkout).
- **Fixed UTC window:** **(2026-12-19 05:17:00Z, 2026-12-26 05:17:00Z]**, using
  the reported #293 snapshot cutoff. Use this same window for both scopes.

| Scope | Comparable `rounds_out` / comparable verdict moves | Older-commit exclusions | Unverified exclusions |
| --- | --- | --- | --- |
| `DanielDziubecki/job-radar` | Unavailable / unavailable | Unavailable | Unavailable |
| Factory-wide (includes job-radar) | Unavailable / unavailable | Unavailable | Unavailable |

The sandbox did not have the VPS journal. Newest qualifying job-radar
exhaustion and its recurrence status **cannot be determined**. The excerpted
December 20 moves are not substitutes: their run SHAs and critique history were
not observed.

## Read-only operator checklist (AC3, AC4)

1. **Get the evidence privately.** Use an authorized read-only view of the VPS
   `events.jsonl` (`~/.local/state/factory/events.jsonl` by default, or under
   the configured `FACTORY_STATE_DIR`). Preserve append order. For counts, get
   the full seven-day window across all repos plus earlier entries needed to
   match its moves to runs. For each of the three historical IDs above and the
   selected current-main exhaustion, get that issue's earlier journal moves
   and runs and its factory issue comments with author, permalink, body, and
   edit history if available. If window coverage cannot be established because
   the journal is missing, incomplete, or unreadable, label counts unavailable;
   don't report a partial scan as a complete window. Keep raw comments, traces,
   journal data and credentials private; record only safe citations, aggregate
   counts, and narrowly paraphrased findings or spec changes.
2. **Select moves, then match runs.** Look up a historical move by exact `id`
   first and verify `repo`, `issue`, `stage`, statuses and outcome. If no ID
   is available, use those fields and the reported UTC interval to locate
   candidates, not to choose among conflicting records. For the comparison,
   take each `spec_critic` move with `from_status: critique`, a
   `to_status`, and outcome `approve`, `changes`, `escalate` or `rounds_out`.
   Compare parsed UTC instants (not timestamp strings); filter the **move's**
   time by the fixed bounds. Count each recorded move once, not its model
   calls, comments or distinct issues. For each move, find the earlier model-run
   row (`model` set, no status move) from the same **nonblank `job_id`, `repo`,
   `issue` and `stage`**, in the journal turn for that move. Use append order
   and the issue's preceding status moves to rule out stale runs; an eligible
   run can precede the window. Require a unique compatible run (`done` for
   approve/changes/rounds_out, `done` or `escalate` for escalate), with no
   contradictory evidence. Do not select the closest row on a tie. A blank
   move trace is normal: `StageRunner.Finish` writes the model row with
   `factory_sha` and optional trace, `IssueStage.ApplyAsync` writes a separate
   move, and `EventLog.For` / `Append` stamp the job ID. A trace conflict, no
   match, multiple candidates, or missing/ambiguous SHA is unverified.
3. **Tally comparable verdicts.** Keep a move only if its uniquely attributable
   run's full `factory_sha` equals the reviewed SHA. Tally a different SHA
   verified as older (e.g. a strict ancestor in authorized factory git history)
   as an older-commit exclusion. A nonmatching SHA not known to be older stays
   in the unverified exclusions; do not silently classify it as older. For
   each scope report comparable `rounds_out` / all comparable verdict moves,
   plus the two exclusion counts. `0/N` with `N > 0` is zero comparable
   exhaustions; a complete window with no matched verdicts at this SHA is
   **no comparable activity**. Neither is the same as unavailable journal data.
   Among **comparable job-radar `rounds_out` moves only**, select the newest
   by parsed move timestamp, using append order for equal timestamps. If no
   such move exists in a readable window, report **no qualifying exhaustion
   found**, with exclusions shown. Never substitute a newer approval or an
   older exhaustion. If the selected move's history is missing, keep that move
   as the selected case.
4. **Verify the two comments for each round.** Reconstruct the issue's journal
   sequence up to the selected move, including the applicable loop start or
   reset and preceding status moves. Follow each refiner `refining` → `critique`
   move to the spec revision it posted, and each critic move to its critique.
   Compute the expected `factory:post <role> issue=<n> turn=<k>` marker from
   `PostedComment.Turn`: `k` counts *all prior* recorded moves with `to_status`
   for that repo/issue, excluding status repairs, not just moves in the window
   or since the last reset. Use a complete prefix or corroborated turn baseline.
   Match the real factory posting account and exact role/issue/turn marker on
   the right issue; `PostedComment.Find` checks author as well as marker and
   the comment's REST ID. Check the sequence against the journal/run records:
   spec as available when the critic read it, critique as posted for the move.
   Compare those versions, not today's latest `## Spec` or whichever comment
   has the closest timestamp. A same-turn retry can PATCH the same comment
   permalink (`PostedComment.PostAsync`); creation time and permalink can
   survive a change of content and trace. Use the edit version tied to the
   successful run, verified against its trace/output or an authorized retained
   snapshot. A superseded or later-edited body without a verified version is
   not historical evidence. Don't resolve missing comments, an author/turn
   mismatch, contradictory traces or conflicting candidate versions by guesswork.
   If available, use an attributable run's trace (or a trace from an independently
   corroborated comment) for optional `factory diagnose --trace <id>` (ADR-020).
   A footer, timestamp or nearby run alone proves neither the move/run match nor
   the body the critic read. Diagnosis may also lack retained input or output.
5. **Compare findings to actual revisions.** For each prior blocker or major,
   cite its critique, the next spec's relevant change or unchanged requirement,
   and the next critique. Mark it **resolved** when the revision addresses it,
   **still open** when the same gap remains, **newly raised** for a distinct
   finding first appearing in that critique, or **unverified** if any link is
   missing or conflicting. Match the requirement and failure, not wording or
   severity counts alone. For the selected exhaustion, **verified recurrence**
   requires a prior major still open in the terminal critique after an intervening
   spec revision. **Verified history without recurrence** requires a complete
   attributable history with no such major. Otherwise, when there is a selected
   exhaustion but evidence cannot settle the comparison, report **qualifying
   exhaustion with unverified history**. This checks what happened in one loop;
   it does not explain the critic's motive or generalize across the sample.

## Synthetic journal check (not production evidence)

These are fabricated, abbreviated journal rows in append order. `JR` stands for
`DanielDziubecki/job-radar`; `AF` stands for `DanielDziubecki/ai-factory`.
Every row has stage `spec_critic`. Run rows have `model` set and no statuses;
move rows have `from_status: critique`, the indicated `to_status`, and no model.
`S` stands for the reviewed full SHA above; `P` stands for a known older ancestor.
Timestamps are UTC in December 2026. A dash means absent.

| Event ID | Time | Repo | Issue | Job ID | Outcome | To status | Factory SHA | Trace |
| --- | --- | --- | --- | --- | --- | --- | --- | --- |
| r1 | 25 08:00 | JR | 1 | j1 | done | — | S | t1 |
| m1 | 25 08:01 | JR | 1 | j1 | rounds_out | ready | — | — |
| r2 | 25 09:00 | JR | 2 | j2 | done | — | S | t2 |
| m2 | 25 09:01 | JR | 2 | j2 | approve | ready | — | — |
| r3 | 25 10:00 | AF | 1 | j3 | done | — | S | t3 |
| m3 | 25 10:01 | AF | 1 | j3 | changes | refining | — | — |
| r4 | 25 11:00 | JR | 3 | j4 | done | — | P | t4 |
| m4 | 25 11:01 | JR | 3 | j4 | rounds_out | ready | — | — |
| m5 | 25 12:01 | JR | 4 | j5 | escalate | needs-human | — | — |

**Expected:** JR 1/2, factory-wide 1/3, with one older and one unverified
exclusion in each scope. Inspect `m1` only, despite its blank trace, the newer
approval `m2`, and the newer but older-commit exhaustion `m4`. Without finding
history, expect a qualifying exhaustion with unverified history. With only
`r2,m2`, expect 0/1 with activity and no qualifying exhaustion. With only `m5`,
expect no comparable activity, not 0% and not unavailable journal data.

To exercise history attribution, extend JR #1 only. Before the window an initial
`planned` → `refining` move is followed by the first five moves below, in order.
For this fixture each refiner/critic move has its own preceding matching run
with the same job ID, repo, issue and stage. Each listed comment version is
verified against that run's output, and each critic input contains the listed
spec version. `k` is the expected turn in the comment's marker for JR #1.
This extension adds no verdict moves inside the window.

| Order | Factory comment/version | k | Spec clause or critique | Recorded move |
| --- | --- | ---: | --- | --- |
| 1 | C1/v1 (`refiner`) | 1 | AC1: "Add a CSV export." | `done` → `critique` |
| 2 | C2/v1 (`spec_critic`) | 2 | `changes`, major: AC1 omits the CSV columns and order. | `changes` → `refining` |
| 3 | C3/v2 (`refiner`) | 3 | AC1: "Add a CSV export named report.csv." | `done` → `critique` |
| 4 | C4/v1 (`spec_critic`) | 4 | `changes`, same major: a filename does not specify columns or order. | `changes` → `refining` |
| 5 | C5/v1 (`refiner`) | 5 | **A:** AC1 adds UTF-8 but still omits columns. **B:** AC1 adds UTF-8 and specifies `id, status` in order. | `done` → `critique` |
| 6 | C6/v1 (`spec_critic`, trace `t1`) | 6 | **A:** `changes`, the same major about columns. **B:** `changes`, only a new major about which time zone a separate AC uses. | `m1`: `rounds_out` → `ready` |

**Manual walk-through results:**

- Counting the base journal, `m1`, `m2` and `m3` match `r1`, `r2` and `r3` at
  `S`. `m4` matches `r4` at `P`; `m5` has no match. Result: **JR 1/2;
  factory-wide 1/3; one older and one unverified exclusion in each**. Only
  `m1` is examined. Without the extension its history is unverified. With
  `r2,m2` alone: **0/1** in both scopes and no qualifying exhaustion found.
  With `m5` alone: **no comparable activity** in either scope, one unverified
  exclusion. Without the journal: **unavailable**, not one of those results.
- In **A**, the C2 major remains at C4 and C6 after the C3 and C5 revisions:
  **verified recurrence**. In **B**, C5 fixes the column gap and C6 raises a
  distinct major, so **verified history without recurrence**. B tests the
  diagnostic, not whether the critic followed its prompt: the current prompt
  calls for approval when a later critique has only a new major.
- For a same-turn retry, let C3/v1 be the original factory post with trace from
  a failed attempt and C3/v2 an in-place retry edit with the trace of the run
  paired to move 3. Both have turn 3 and the same permalink. The verified
  retry output and ensuing move support v2, not v1. If C3 is missing, its
  author is not the factory account, its marker says turn 2, its trace conflicts
  with the verified retry, or only an unverifiable later edit remains, the
  C2 → C4 comparison is unverified. Likewise, remove C5 and the terminal
  comparison cannot be verified in either history. None of those comment
  gaps alone changes the journal count.
