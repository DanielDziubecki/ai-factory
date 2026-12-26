# Spike #295: does `rounds-out:reviewer` recur after ADR-135?

## Result at the UTC snapshot

Observation window: **(`2026-12-19T05:22:50Z`, `2026-12-26T05:22:50Z`]** (start excluded, end included). The sandbox has a local source checkout, but no authorized VPS event snapshot, runtime deployment records, or authenticated review history. The ten entries quoted in #295 are historical context, not a complete log or proof that any job ran the change. No live check ran.

| Question | Result |
| --- | --- |
| Reviewer `rounds_out` across all repositories | Unavailable |
| Confirmed post-change / confirmed pre-change / unknown provenance | All three subtotals unavailable; no event inventory to classify |
| Did post-ADR-135 exhaustion reach **three in seven days**? | **Unknown** |
| Was any unresolved blocker or major confirmed on two reviewed heads? | **Not verified**; the needed comparisons are unavailable, not evidence that none repeated |

This does not show the problem is fixed. No remediation is proposed from the excerpts; the next step is to collect the minimum evidence below.

## 1. Count the fingerprint without filing issues

Use the authorized judge input for the whole window, including all product repositories, not one repo's dashboard or a truncated evidence list. `FactoryState.EventsPath` identifies the executor's `events.jsonl` (default `~/.local/state/factory/events.jsonl`; use the executor's configured state directory). On the VPS, read the log in place or use an authorized, point-in-time snapshot. Verify coverage through the chosen end, including any needed rotated segments, without double-reading records when stitching segments. If running a fresh observation, record a new UTC end once and subtract exactly seven days. Preserve both bounds in the report.

[`JudgeCommand`](../../src/Factory.Cli/JudgeCommand.cs) uses [`EventReader.All`](../../src/Factory.Core/Notify/EventReader.cs) and [`Detectors.Find` / `RoundsOuts`](../../src/Factory.Core/Friction/Detectors.cs). `friction.yml` sets `window_days: 7` and `rounds_out.min_count: 3`. The detector excludes the judge's own lines and tick waits, then counts every event with `stage = reviewer`, `outcome = rounds_out` and `start < ts <= end`, irrespective of repo, actor, or model. Count rows, not distinct issues, jobs, or traces. Do not use the median-loop metric from [#235](235-review-rounds.md), which has different bounds and grouping. A loop that stops with a blocker can emit `escalate` instead; it is outside this fingerprint even if it reached its budget. CI-only exhaustions that emit `rounds_out` are inside it.

For a local, read-only replay on Python 3, set `LOG` to the authorized snapshot path and `END` to the recorded UTC end in the command below. It prints only correlation fields (not event messages), and flags records that need coverage or parsing checks. Run privately; share only the aggregate and the event references needed to support it.

```sh
python3 - "$LOG" "$END" <<'PY'
import json
import re
import sys
from datetime import datetime, timedelta

path, end_text = sys.argv[1:]

def instant(text):
    # Factory timestamps are ISO 8601. Keep the seventh digit (.NET ticks)
    # because truncating to microseconds would miscount at the upper edge.
    if not isinstance(text, str) or not re.fullmatch(
        r'\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d(?:\.\d{1,7})?(?:Z|[+-]\d\d:\d\d)', text
    ):
        raise ValueError('unsupported timestamp')
    dt = datetime.fromisoformat(text.replace('Z', '+00:00'))
    fraction = re.search(r'\.(\d{7})', text)
    return dt, int(fraction[1][-1]) if fraction else 0

end = instant(end_text)
start = end[0] - timedelta(days=7), end[1]
count = skipped = 0
try:
    with open(path, encoding='utf-8-sig') as log:
        for line in log:
            if not line.strip():
                continue
            try:
                event = json.loads(line)
            except ValueError:
                skipped += 1
                continue
            if not isinstance(event, dict) or (event.get('stage'), event.get('outcome')) != ('reviewer', 'rounds_out'):
                continue
            try:
                ts = instant(event.get('ts'))
            except ValueError:
                skipped += 1
                continue
            if start < ts <= end:
                count += 1
                print(json.dumps({key: event.get(key) for key in ('id', 'ts', 'repo', 'issue', 'job_id')}))
except (OSError, UnicodeError):
    sys.exit('Count unavailable: log could not be read completely; do not use any preceding rows as a total.')
print(f'Observed matching rows: {count}; malformed lines or unsupported candidate timestamps: {skipped}')
PY
```

Reconcile the inventory with the detector selection above at the **same bounds**. In particular, `Spend.Ts` uses .NET's invariant timestamp parser: if the replay flags an unsupported timestamp, check it with `Spend.Ts` before treating the selection as equivalent. `EventReader.All` ignores malformed JSON; malformed or missing data can still make an otherwise matching judge count partial as an account of what actually happened. A readable empty snapshot is not proof of complete coverage. If a judge report for that exact end is available, compare its Count (not its displayed evidence length); a new judge invocation chooses a new end and isn't an exact cross-check. Do not run `judge --apply`.

## 2. Attribute the revision of each exhaustion

The implementation is [`427feafe4c69e9d36479d6f3ff06dc3ea1266d6d`](https://github.com/DanielDziubecki/ai-factory/commit/427feafe4c69e9d36479d6f3ff06dc3ea1266d6d), which added review modes and the previous-head diff in `Review.cs` / `StageCommand.cs` and updated the reviewer prompt. It was merged in `1a3ae081f4d8115a4c5898a4c26cef11cd86791c`; `4cb28cce3c6c5fff5fed0a4ea4a3a0bd20a8d76f` renumbered the decision to [ADR-135](../decisions/ADR-135-review-rounds.md). None of these dates or the current VPS `HEAD` establishes which revision ran an earlier job.

1. For a selected event, keep its ID, timestamp, repo, issue and job ID. `IssueStage.ApplyAsync` records the move without `factory_sha` or `trace_id`; `EventLog.For` / `Append` supplies the job ID. In the **whole** log (a run can start outside the observation window), look for the successful reviewer model run behind the move using the same nonempty `job_id`, `repo` and `issue`; check stage, model presence, outcome and ordering. Use its recorded `factory_sha` and retain the run ID and trace reference. A job ID alone or the closest timestamp cannot establish a match. If needed, use the authorized Langfuse stage metadata in [Observability](../OBSERVABILITY.md) to corroborate the run and its revision. A ticket trace can contain multiple rounds; use the matching stage/job, not just the trace ID.
2. If the run cannot be identified, or it's a CI-only move (`StageCommand.SendBackForCiAsync` can consume a round without a model), look for independent deployment evidence tying the same job or its execution interval to the exact executor, build and prompt checkout in service then. Use the job's worker/build record or the VPS rollout/startup record with pinned revision and no intervening change; a GitHub merge, unscoped deploy time or neighboring job's SHA is insufficient. Verify runtime provenance if the recorded checkout SHA may not describe the binary or prompt that ran. A CI-only exhaustion can be post-change by revision, but does not show the reviewer used the new prompt.
3. In an authorized factory checkout with the relevant commits, verify code **and** prompt at that revision. `git merge-base --is-ancestor 427feafe4c69e9d36479d6f3ff06dc3ea1266d6d <verified-factory-sha>` is a starting point. Use `git show` at that SHA to check `src/Factory.Cli/StageCommand.cs`, `src/Factory.Core/Stages/Review.cs` and `factory/prompts/reviewer.md` if a revert, fork, cherry-pick or checkout mismatch is possible. Only label **post-change** if the runtime evidence establishes an implementation in service, **pre-change** if it establishes a revision before the change, and **unknown** if it cannot resolve the job, deployment or version relative to the change. A non-ancestor isn't automatically pre-change. Note any verified disabled or reverted deployment separately rather than counting it as post-change.

Keep one row per selected event: UTC, event ID, issue link, attribution result, executor SHA if verified, and the matching run or deployment reference (or a short explanation of the gap). Report `total = post + pre + unknown` for the observed inventory. If coverage is incomplete, label those counts partial; if the log is unavailable, mark all counts unavailable.

## 3. Compare the rounds, not the summaries

For each confirmed post-change exhaustion, read the issue's recorded moves going back through that review loop, even before the window start. [`MovesSinceHuman`](../../src/Factory.Core/Notify/EventReader.cs) counts `in-review` → `in-dev` moves since the last move out of `needs-human`, excluding merge conflicts. Check the actual budget for the running revision if needed. Do not use the number of comments to reconstruct that count: retries can edit a comment in the same turn; a single round can be copied to both issue and PR; an MVP can get an extra approval *event* at exhaustion. Keep earlier rounds that actually supplied the exhausted budget, and annotate pre/post/unknown provenance per round if available so a loop spanning a rollout isn't mistaken for a wholly post-change loop.

- Open the issue and associated PR in authorized GitHub; read their conversation comments (not only formal PR reviews). Verify the posting account and expected reviewer footer. If necessary use a paginated **GET** of `repos/<owner>/<repo>/issues/<number>/comments` for the issue and PR numbers to inspect GitHub's author, comment URL, creation/edit time and hidden `factory:post` turn marker privately. Use those fields, the PR link, job-linked trace when available, and stored head or verdict to link comments to moves. Deduplicate issue/PR copies. Time alone, the current PR head, or an issue-wide trace by itself doesn't resolve an ambiguous match. If editing overwrote the relevant evidence and no trustworthy copy remains, mark it unknown.
- For a model comment, record the dated comment link, `Reviewed … at <sha>` and the `## Review:` verdict when known. Keep the verdict separate from the event outcome (`changes requested` can result in `rounds_out`). For a CI send-back, use the dated CI comment and CI run/check link, `CI failed on … at <sha>` and the footer `from CI; no model ran`; record **CI only**, with no model verdict or finding. Do not copy failed job logs.
- Compare model comments' blockers and majors in `Spec` and `Standards`. For a **repeated unresolved** finding, identify the same unmet AC, rule or specific defect raised in both attributable reviews on distinct heads, and verify that it remains unmet at both heads from the reviewed content or attributable test evidence. For example, open both commit links or inspect the verified paths at those SHAs with `git show <head>:<path>` in the product repo. A shared file, similar summary or the same event outcome is insufficient. **Different finding** means the later review raises a distinct unmet requirement or defect; it doesn't say the older one was fixed unless the evidence shows that too. A CI-only round neither supplies a finding nor resolves one. If head content, the match, or the defect comparison is unavailable, mark that comparison **unknown/partial** and say what would resolve it (e.g. an archived diff at the reviewed SHA or the stage/job-to-comment link). An unavailable GitHub compare doesn't rule out inspecting each commit separately.

Use a row per attributable round: `repo#issue | exhaustion event ID | round UTC and comment link | head | verdict or CI-only | requirement/defect and evidence from the reviewed head | comparison`. Report sanitized summaries and references, never raw logs, credentials or dumps of comment bodies. If one confirmed comparison exists, report it even when a different pair remains unknown.

## 4. State two conclusions independently

- **Threshold:** three confirmed post-change events meet it even if other provenance is unknown. If coverage is complete and `post + unknown < 3`, it was below threshold; if `post < 3` but unknowns could reach three or coverage is incomplete, report that only the observed lower bound is below three and that the threshold result is unknown. Zero confirmed post-change events with no evidence of post-change review activity does not show improvement. This is only a conclusion about `rounds-out:reviewer`, not every budget stop.
- **Repeated finding:** say whether any pair was confirmed and link it; if no comparison confirms one but the evidence is partial, say **not verified** rather than **none**. Reaching the detector threshold does not prove a repeated finding; finding one does not prove that the threshold was reached. Cite coverage (including partial rollout or mixed-version loops) before suggesting any follow-up, and tie it to the verified type of evidence. No runtime, budget, or prompt change is part of this spike.

## Manual verification (synthetic, not production evidence)

### Counting and provenance (AC1, AC3, AC4)

Use a fixture snapshot of `2026-01-08T12:00:00Z`, with a start of `2026-01-01T12:00:00Z`. All rows are `reviewer` / `rounds_out` unless specified; they have distinct event IDs. `old` and `new` stand for revisions verified not to contain and to contain the change, respectively; the dates here are only placeholders.

| Event | UTC time (January 2026) | Issue | Runtime evidence |
| --- | --- | --- | --- |
| Edge-start | 01 12:00 | example/one#11 | `new` |
| A | 02 12:00 | example/one#12 | Unique reviewer run in the same repo, issue and job; `new` |
| B | 03 12:00 | example/two#12 | Unique reviewer run in the same repo, issue and job; `old` |
| C | 04 12:00 | example/two#13 | CI-only move; no matching run or deployment evidence |
| Other stage | 05 12:00 | example/one#14 | `spec_critic` / `rounds_out` |
| D | 08 12:00 | example/two#15 | Unique reviewer run in the same repo, issue and job; `new` |
| After end | 08 12:01 | example/one#16 | `new` |
| After end by one tick | 08 12:00:00.0000001 | example/one#17 | `new` |

- Expect A, B, C and D only: total **4**, post **2**, pre **1**, unknown **1**. Confirmed post is below three, but whether actual post reached three is unknown. A reviewer run for another issue or repository with C's job ID does not change this.
- Supply a deployment record covering C's actual CI executor and job, pinned to `old`. Expect **4 = 2 post + 2 pre + 0 unknown**; post is below three with full coverage. Instead pin C to `new`: expect **4 = 3 post + 1 pre + 0 unknown**; the threshold is met. Neither result decides whether a finding repeated.
- Remove access to the log. Expect total and all three subtotals to be **unavailable**, not zero, and no threshold conclusion.

### Round comparisons (AC2, AC3, AC4)

Use factory-authored comments on `example/one#12` and its linked PR in a synthetic loop with a four-round budget. Model copies have `## Review: changes requested`, `Reviewed <PR URL> at <head>`, and the reviewer footer; their turn markers and stage-job evidence match the moves. Head labels here stand for distinct commits. Confirm the heads against the indicated evidence, not the current PR head.

| UTC time (January 2026) | Round evidence | Expected classification |
| --- | --- | --- |
| 01 11:00 (before window) | Model changes on head A: major, AC2 requires preserving seconds; `Report.cs` truncates them. The file at A confirms it. | First observation, retained in history |
| 01 14:00 | Model changes on head B: major, AC2 still fails to preserve seconds; `Report.cs` at B confirms it. | Repeated unresolved finding across A and B |
| 01 18:00 | CI send-back on head C: `CI failed on … at <head>` and `from CI; no model ran` footer. | CI only, not a finding or evidence the finding was fixed |
| 02 12:00 (event A) | Model changes on head D: major, `Report.cs` exports incorrect column headers; at D seconds are preserved. | Different finding in the same file |

Repeat with head B unavailable or two plausible, conflicting model comments for B and no trace match. Expect B's comparison to be **unknown/partial** and no confirmed repetition in that variant (not proof that nothing repeated). A verified `rounds_out` count does not fill that gap.
