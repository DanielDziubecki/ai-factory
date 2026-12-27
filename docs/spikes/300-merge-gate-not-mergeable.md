# Spike #300: did the merge gate run out of conflict rebuilds?

**Result: unknown for all 11 cases.** The Dec 27, 2026 05:17 UTC snapshot of issue #300
records 11 `merge_gate:not_mergeable` reports for job-radar, all quoting “the PR conflicts with main”.
No historical VPS event log or gate execution record was available in the developer sandbox.
The snapshot is evidence of what the judge reported, not evidence that the gate used both retries.

## The fixed sample (AC1)

**S** = issue #300's Dec 27 snapshot, not independently verified. All rows are for
`DanielDziubecki/job-radar`; S lists stage `merge_gate`, outcome `not_mergeable`, reason
“the PR conflicts with main”, and describes moves **into** `needs-human`. S does not give the
source status, so the exact move is unavailable. Times are UTC in 2026 at the snapshot's minute
precision. Exact log time, PR number, PR head SHA, and independently verified event fields are
unavailable in every row. **G** = no VPS event/preceding history or execution evidence for this ID:
reset boundary, qualifying IDs and count unavailable; running revision, ADR-099 and ADR-158 unconfirmed.

| Event ID | UTC (S) | Issue (S) | Stage : outcome (S) | Status move (S) | Reason (S) | Verified log / version | Category |
| --- | --- | --- | --- | --- | --- | --- | --- |
| `01a2a05c-cfd8-7f1b-afc4-a4ae53ffa792` | 12-23 00:46 | #264 | `merge_gate:not_mergeable` | unavailable → `needs-human` | the PR conflicts with main | G | inconclusive |
| `01a2a0d7-c95b-7562-a8d0-052c5b4450e8` | 12-23 03:00 | #305 | `merge_gate:not_mergeable` | unavailable → `needs-human` | the PR conflicts with main | G | inconclusive |
| `01a2a0d8-dde0-7a62-a3cd-2d5651242361` | 12-23 03:01 | #265 | `merge_gate:not_mergeable` | unavailable → `needs-human` | the PR conflicts with main | G | inconclusive |
| `01a2a0dd-4716-7e3a-9d96-7fc7c834c838` | 12-23 03:06 | #308 | `merge_gate:not_mergeable` | unavailable → `needs-human` | the PR conflicts with main | G | inconclusive |
| `01a2a17c-9342-70b6-91ee-fced7e1dfa36` | 12-23 06:00 | #271 | `merge_gate:not_mergeable` | unavailable → `needs-human` | the PR conflicts with main | G | inconclusive |
| `01a2a18c-8e41-7da6-a121-d7332628c5e8` | 12-23 06:17 | #307 | `merge_gate:not_mergeable` | unavailable → `needs-human` | the PR conflicts with main | G | inconclusive |
| `01a2a1cd-6666-721b-aa41-f629fd70e566` | 12-23 07:28 | #295 | `merge_gate:not_mergeable` | unavailable → `needs-human` | the PR conflicts with main | G | inconclusive |
| `01a2a20b-383f-765e-9314-a6ef94762673` | 12-23 08:36 | #268 | `merge_gate:not_mergeable` | unavailable → `needs-human` | the PR conflicts with main | G | inconclusive |
| `01a2a493-1f10-7eea-a27f-633a51da080f` | 12-23 20:23 | #364 | `merge_gate:not_mergeable` | unavailable → `needs-human` | the PR conflicts with main | G | inconclusive |
| `01a2a886-edbf-7233-884a-59a1ea7c1fe1` | 12-24 14:49 | #430 | `merge_gate:not_mergeable` | unavailable → `needs-human` | the PR conflicts with main | G | inconclusive |
| `01a2a921-7c84-7cf9-9980-65d3534c7203` | 12-24 17:37 | #411 | `merge_gate:not_mergeable` | unavailable → `needs-human` | the PR conflicts with main | G | inconclusive |

Totals: **0 confirmed exhaustion, 0 confirmed other explanation, 11 inconclusive (11 total).**

## Replay on the authorized VPS (AC1, AC2, AC5)

Run under the executor account. [SETUP.md](../SETUP.md) documents the cron checkout at
`~/src/ai-factory` and the default state directory `~/.local/state/factory`. If the historical run
used `FACTORY_STATE_DIR`, use that directory instead. Pass the event IDs from the fixed sample as
arguments (space-separated, without backticks; no `trace_id` required). Read the complete historical
log or an authorized log export in original append order, with pre-window records. If using rotated
segments, verify their order and coverage before combining them into the input stream; do not sort
by `ts` or ID. This is an offline read, not a replay of the tick or of `merge-gate` itself.

```bash
# For one row: set -- 01a2a05c-cfd8-7f1b-afc4-a4ae53ffa792
# For the full sample, put all 11 IDs from the table after `set --`.
state_dir=${FACTORY_STATE_DIR:-"$HOME/.local/state/factory"}
python3 -I - "$state_dir/events.jsonl" "$@" <<'PY'
# replay-300
import json
import re
import sys

path, *ids = sys.argv[1:]
if not ids or len(ids) != len(set(ids)):
    sys.exit('supply distinct target event IDs')
wanted = set(ids)
fields = ('ts', 'repo', 'issue', 'pr', 'head_sha', 'stage', 'outcome',
          'from_status', 'to_status', 'reason', 'job_id', 'factory_sha')
conflict = 'the PR conflicts with main'
blocked = re.compile(r"GitHub won't merge the PR now \(merge state (behind|blocked|clean|dirty|draft|has_hooks|unknown|unstable)\)")
found, history = {}, {}
last_bad_line = 0


def prefix(rows, reset_on_rebuild):
    boundary_id = boundary_line = None
    qualifying = []
    for number, key, human, manual, send_back in rows:
        if human or (reset_on_rebuild and manual):
            boundary_id, boundary_line = key, number
            qualifying.clear()
        elif send_back:
            qualifying.append(key)
    return dict(boundary_id=boundary_id, boundary_line=boundary_line,
                qualifying_ids=qualifying, count=len(qualifying),
                unreadable_since_boundary=last_bad_line > (boundary_line or 0))


def target_row(e, number):
    row = {k: e.get(k) for k in fields}
    reason = row['reason']
    is_blocked = isinstance(reason, str) and blocked.fullmatch(reason) is not None
    move = (row['from_status'], row['to_status'])
    if (row['stage'], row['outcome']) == ('merge_gate', 'not_mergeable') and move == ('in-review', 'needs-human'):
        kind = 'conflict escalation' if reason == conflict else (
            'blocked escalation' if is_blocked else 'unknown-cause escalation')
    elif (row['stage'], row['outcome']) == ('merge_gate', 'attention') and move in (
            ('ready-to-merge', None), ('ready-to-merge', 'ready-to-merge'), (None, None)):
        kind = 'attention hold'
    else:
        kind = 'not a target move'
    if reason is not None and reason != conflict and not is_blocked:
        row['reason'] = 'unrecognized; inspect locally'
    return dict(row, id=e['id'], log_record='found', line=number, event_kind=kind)


try:
    with open(path, 'rb') as log:
        for number, line in enumerate(log, 1):
            if not line.strip():
                continue
            try:
                e = json.loads(line.decode('utf-8'))
            except (ValueError, RecursionError):
                last_bad_line = number
                continue
            if not isinstance(e, dict):
                last_bad_line = number
                continue
            key = e.get('id')
            key = key if isinstance(key, str) and key else None
            repo, issue = e.get('repo'), e.get('issue')
            valid_issue = isinstance(repo, str) and type(issue) is int
            human = e.get('from_status') == 'needs-human'
            manual = (e.get('stage'), e.get('outcome')) == ('command', 'rebuild')
            send_back = (e.get('stage'), e.get('outcome')) == ('merge_gate', 'conflicts_with_main')
            mine = history.get((repo, issue), []) if valid_issue else []
            if key in wanted:
                if key in found:
                    found[key] = {'id': key, 'log_record': 'duplicate'}
                else:
                    row = target_row(e, number)
                    if row['event_kind'].endswith(' escalation'):
                        row['append_prefix'] = (dict(without_rebuild_reset=prefix(mine, False),
                                                     with_rebuild_reset=prefix(mine, True))
                                                if valid_issue else None)
                    found[key] = row
            if human or manual or send_back:
                if valid_issue:
                    history.setdefault((repo, issue), mine).append((number, key, human, manual, send_back))
                else:
                    last_bad_line = number
    absent = 'missing'
except OSError:
    found.clear()
    absent = 'unreadable log'
for key in ids:
    print(json.dumps(found.get(key, {'id': key, 'log_record': absent})))
PY

```

Compare the exact-ID results to S; retain any discrepancy, don't substitute a similar row from
another run. The current gate logs UTC `ts` (keep all recorded digits), `pr`, and `head_sha`.
JSON `null` means a field was unavailable in the matched record. `attention` is a hold without a
needs-human status move (current records have no move fields), not one of these escalations.
The replay prints known gate reasons only; check unrecognized reasons privately against the
historical source and report a safe paraphrase, not raw log text.

### From append order to decision-time evidence (AC2)

The judge's `Detectors.Escalations` in `src/Factory.Core/Friction/Detectors.cs` groups moves to
`needs-human` by stage and outcome inside its window. It does not join any prior attempts. Under
ADR-099 the gate instead calls `EventReader.OutcomesSinceHuman` in `MergeGateRun.DecideAsync`
before applying a move. Its input is the entire log as then read for the **same repo and issue**;
changes of PR number or head don't reset it. Neither the review-round count nor the judge window
is the input. Count `merge_gate:conflicts_with_main` by stage and outcome, regardless of move
fields, **after** the last reset. With ADR-158 active the reset is the last event whose `from_status`
is `needs-human` **or** whose stage/outcome is `command:rebuild`; before that change it is only
`from_status == needs-human`. Neither variant filters the reset by `to_status`.

`append_prefix` reports both variants as hypotheses, excluding the target and everything after
its line. Cite the chosen variant's boundary ID and line (or that no reset was seen), its
qualifying IDs and count. A null boundary line means start of **available** history, not proven
start of the issue. A null ID on an observed line means its ID was unavailable. The
`unreadable_since_boundary` flag identifies an unreadable or unusable history candidate in the
counting range; even a clean scan can't detect missing segments. Check retention, ordering and
coverage back to the last applicable reset in the gate's read (or the issue's first event if none).
Use a faithful snapshot of the log used by that invocation if one survives; a later restoration or
repair can change what the reader sees.

In today's code the gate reads the count, does more work, edits the issue's labels, and only then
appends the escalation. Another writer can append a reset or a send-back between the read and that
append. `ts` and UUID creation time are not the read time or proof of append order. Pin the read to
a prefix using a contemporaneous read snapshot, or bound it with process timing and writer evidence
so the possible histories all give the same conclusion about the limit. A reset that could have
landed on either side of the read can change that conclusion. If you cannot narrow it down, report
only the append-time reconstruction and the timing gap. A send-back event records a move to
`in-dev`, not a successful developer run or a rebuilt push; verify those separately with a matching
developer result and PR head history if investigating why the new head still conflicted.

## Which gate ran? (AC3)

1. Start with the matched event's exact UTC time, repo, issue, PR and head, and job ID if present.
   Determine whether it came from the long-lived tick or a manual/workflow gate run. The current
   tick calls the gate in-process (`TickCommand.MergeGateAsync` → `MergeGateCommand.TickAsync`),
   and its log can corroborate an issue/PR/move but does not normally join that line to an event ID
   or binary revision. Current `MergeGateRun.Append` doesn't itself stamp `factory_sha`.
2. Use the actual runner checkout's reflogs for checkout candidates; use retained cron/workflow
   execution records or archived artifacts to link the **producing invocation** to a source
   revision. One sufficient chain would be an event ID linked to an execution ID, with a retained
   build record or immutable artifact manifest for that execution that identifies the built code and
   loaded config. Where using checkout timestamps, also establish the executable was built from
   that clean tree, when it started, and that it produced the event. A pull can happen after a tick
   starts; the checkout at escalation time needn't be the code already loaded by that process.
   Today's HEAD, an ADR date, a nearby stage's `factory_sha`, or even a uniquely plausible reflog
   entry without execution linkage is not confirmation.
3. For each row cite the event ID and the invocation/build evidence for the resolved revision, then
   cite the source and config at that revision. Check **separately** for ADR-099's automatic
   rebuild branch, limit and eligible transitions, and for ADR-158's count-reset predicate (also
   check the `/rebuild` transition if investigating command availability). Mark the revision and the
   applicable behavior unconfirmed when the evidence can't establish them.

Read-only starting points on the VPS (use the actual checkout and log paths). The tick filter is a
locator for conflict moves with the snapshot's issue numbers in the documented format, not a join:
lines can lack timestamps/repo and can come from more than one invocation. Match the retained
runner records for the exact event time and process; a cron start line alone does not identify a build.

```bash
checkout="$HOME/src/ai-factory"
state_dir=${FACTORY_STATE_DIR:-"$HOME/.local/state/factory"}
grep -nE '^merge gate #(264|305|265|308|271|307|295|268|364|430|411) PR #[0-9]+: moved in-review → needs-human, the PR conflicts with main$' \
    "$state_dir/tick.log"
# If cron's service journal was retained, look for the tick's launch (widen before the first case if needed).
journalctl --utc --no-pager -t CRON --since '2026-12-22 00:00:00 UTC' --until '2026-12-25 00:00:00 UTC' \
    --grep='CMD.*dotnet run --project src/Factory.Cli -- tick --all --apply' \
    --output=json --output-fields=_BOOT_ID,_PID |
    python3 -I -c 'import json, sys
for line in sys.stdin:
    row = json.loads(line)
    print(row.get("__REALTIME_TIMESTAMP"), row.get("_BOOT_ID"), row.get("_PID"))'
git -C "$checkout" reflog show --date=iso-strict --format='%gD %H' HEAD
# Use only a revision from the execution evidence, entered by the operator as a full SHA.
# Once revision is set, inspect the gate and config at that revision without checking it out:
if printf '%s\n' "${revision:-}" | grep -Eq '^[0-9a-f]{40}$'; then
    git -C "$checkout" grep -nE 'ConflictRebuilds|MergeGate\.Rebuild|OnNotMergeable|conflicts_with_main|OutcomesSinceHuman|needs-human|"rebuild"|on: rebuild' \
        "$revision" -- src/Factory.Core/Attention/MergeGate.cs src/Factory.Core/Attention/MergeGateRun.cs \
        src/Factory.Core/Notify/EventReader.cs factory/config/transitions.yml
fi
```

Inspect the surrounding functions if an implementation differs; a missing grep match is not proof
of no rebuild path. Two source landmarks in git are `1df19d2165cf2393ac93f49bf489be50bfca1ca8`
(ADR-099: gate checks for a conflict before escalation and allows two send-backs; its parent has
no automatic conflict rebuild path) and `cc3fc19227091ea7b294e7cadeebf53550bcddf6` (adds the
`command:rebuild` reset to `OutcomesSinceHuman`; its parent resets only on `from_status == needs-human`).
The protected `/rebuild` transition landed separately in `d259a3fe44e16c361d5e2ffd70afbdb0ee3bf989`,
so don't infer command availability from the reader predicate. These are repository facts, not VPS
rollout evidence. Check the code and config actually loaded, not merely ancestry or dates.

## Classify each case (AC4)

Use the first applicable row. A verified conflict escalation means a matching event with the
`in-review` → `needs-human` move, `merge_gate:not_mergeable`, and a reason that the confirmed gate
uses for a conflict. In the current implementation `not_mergeable` also covers a blocked PR, so
neither the fingerprint nor the status move alone proves a conflict.

| Category | Evidence required |
| --- | --- |
| **confirmed exhaustion** | Verified conflict escalation, confirmed running gate with automatic rebuilds, and sufficient decision-time history to show the applicable count met or exceeded that gate's limit. Cite the revision/behavior, reset and qualifying IDs, and what pins or bounds the read. |
| **confirmed other explanation** | Affirmative evidence of a different path, e.g. a verified conflict escalation from a confirmed older gate without automatic rebuilds, or a verified blocked escalation whose reason matches the blocked branch of the confirmed gate. Cite the event and that path; prior send-backs do not change the cause. |
| **inconclusive** | Neither threshold is met. Cite the evidence that exists and name what is missing: exact event or cause, running build/config, sufficient history, or time-of-read evidence. Two visible send-backs are not proof of exhaustion. |

To check the rubric offline, use synthetic conflicts with two send-backs: a matching build record
and complete, read-pinned history at limit 2 give **confirmed exhaustion**; only a nearby stage's
SHA or today's HEAD gives **inconclusive**. A confirmed pre-ADR-099 build with a verified conflict,
or a verified blocked PR with two prior send-backs and a confirmed blocked path, gives **confirmed
other explanation**. With a confirmed ADR-158 build, an unreadable history range or a `/rebuild`
that might be on either side of the read leaves **inconclusive** if it could change the threshold
result. These checks are synthetic, not evidence about the sample.

**Next step:** retrieve the exact-ID rows and retained execution evidence before drawing a policy
conclusion. For a missing or ambiguous row seek the original VPS log or a verified backup covering
its append position. For history gaps seek earlier segments and read/writer evidence as above. If
execution provenance is missing even after checking the runner records, keep the case inconclusive;
for future cases consider recording the producing gate revision and decision-time rebuild count and
reset ID in one place. This sample supports closing the evidence gaps, not changing retry limits,
merge checks or transitions. Share only the selected evidence and safe citations, never raw logs.
