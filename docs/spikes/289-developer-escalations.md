# Spike #289: why the developer sends work to Daniel (`escalation:developer:escalate`)

The judge filed `escalation:developer:escalate` (#289): 26 moves to needs-human from the developer
with the outcome `escalate` in the 7 days up to 2026-12-25 05:17 UTC, over friction.yml's
`escalation.min_count` of 4. This document says how that count is computed, sorts the 12 events
#289 quotes by cause, marks which of them may predate ADR-155 (the developer starts on fresh `main`
after its dependencies), gives Daniel a read-only command that prints all 26 with their provenance,
and proposes at most three follow-ups. It is read from the code on `main`. The developer who wrote
it could not read the VPS's `events.jsonl`, Langfuse or job-radar's issues, so every value only the
VPS holds is written **not available to the developer**, next to the command that prints it. No
number here is estimated.

This spike changed no prompt, schema, config, threshold, budget, transition rule, script, test or
code. The only file it adds is this one: `factory/**`, `.github/**`, `src/**`, `tests/**`,
`scripts/**` and `products/**` are untouched.

## How #289's count is computed

**The window.** `factory judge` (`src/Factory.Cli/JudgeCommand.cs`) takes `now` once and calls
`Detectors.Find` (`src/Factory.Core/Friction/Detectors.cs`). `Find` drops the tick's journaled waits
(`EventReader.IsWait`: `stage` `tick`, `outcome` `waits`) and every event with `stage` `judge`, then
keeps the events whose `Spend.Ts` (a `DateTimeOffset.TryParse` with `AssumeUniversal`) is in
**(now − window_days, now]**: `ts > from && ts <= now`, with friction.yml `window_days` 7. An event
without a parsable `ts` is never in the window.

**The detector.** `Detectors.Escalations` keeps the window's events with `to_status` `needs-human`
(`TransitionRules.NeedsHuman`), drops the outcome `no_output` (`IssueStage.NoOutputOutcome`, counted
under `stage_failure`) and drops `Metrics.IsRequiredApproval` (`src/Factory.Core/Ui/Metrics.cs`: the
two sign-off moves `plan-review`/`plan_critic`/`approve` and `design`/`ux_designer`/`done`, ADR-160).
It groups the rest by (`stage`, `outcome`) and names each group `escalation:<stage>:<outcome>`. Any
repo and any issue count; an event without an issue counts too. The finding's Count is the number of
events in the group (`Finding.Count => Evidence.Count`), oldest first by `Ordered(g)`.

**What #289 shows.** `FrictionIssues.Body` (`src/Factory.Core/Friction/FrictionIssues.cs`) lists the
newest `evidence_max` (friction.yml: 12) with `Evidence.TakeLast`, and prints `now` to the minute
("as of 2026-12-25 05:17 UTC"). Each event's text is `Detectors.ToEvidence`'s `Detail`: `error`, else
`summary`, else `reason`, masked and cut to `DetailMax` (160) characters, which is why each excerpt in
#289 ends in "…". `Escalations` uses the `Ordered` overload *without* the run join that
`MetricLimits` and `LoopLimits` use, so #289's trace column is empty and its evidence names no
`factory_sha`. `FrictionIssues.Event` writes one judge event per issue opened or updated: `stage`
`judge`, `actor` `system`, `repo` `DanielDziubecki/ai-factory`, `issue` 289, `outcome`
`friction_opened` or `friction_updated`, `reason` `escalation:developer:escalate count 26`, `ts` = the
judge's exact `now`. The command below finds the window from it.

**What a developer escalation is.** transitions.yml has
`{from: in-dev, to: needs-human, by: developer, on: escalate}`. `IssueStage.Decide`
(`src/Factory.Core/Stages/IssueStage.cs`) resolves it; the developer's escalate has no `bound`, so it
is never `HumanBrief.RoundsOut` text, and it is no required approval, so its `Summary` is
`HumanBrief.Escalated(role, output)` (`src/Factory.Core/Stages/HumanBrief.cs`): the model's `brief`
(`HumanBrief.Of`), else "It asks: " and the question, else the fixed "The developer asked a question it
can't settle alone. …". `IssueStage.ApplyAsync` writes the move with `stage` and `actor` `developer`,
`outcome` `escalate`, `from_status` `in-dev`, `to_status` `needs-human` and
`summary` = `HumanBrief.Clean(decision.Summary)`, stored at most `HumanBrief.Stored` (500)
characters. The move has no `model` or `factory_sha`; `EventLog.Append` stamps the stage's `job_id`,
and the run event (`StageRunner`) of the same job carries `factory_sha`.

## When ADR-155 went live

ADR-155 (`docs/decisions/ADR-155-developer-starts-on-fresh-main-after-its-dependencies.md`, accepted
2026-12-22) has two parts: the forced-fetch worktree (`ed93ea5`, `Development.cs`) and the wait for
unmerged dependencies (`05f9809`, `DependencyGate.cs`, `Tick.cs`, `StageCommand.cs`); the ADR file
itself is `00d2c60`. All three reached `main` together in **one merge, PR #264:
`621bc9cf147d551d9b06c77563b1a8f419b8fc74`** (2026-12-22 20:58:37 UTC). The rule here: the line is
the first commit on `main` that has both the ADR file and the code it describes, which is that
merge. The command takes it as `A` and prints it in its header.

A run's provenance comes from the `factory_sha` its run event recorded, never from the clock,
because a merge reaches the live factory only when the VPS checkout is pulled:
- **after**: the sha has `621bc9c` as an ancestor (`git merge-base --is-ancestor`);
- **before**: the sha is in `main`'s history and git says it lacks `621bc9c`;
- **unknown**: the move has no `job_id`, no run with a model of the same repo, issue and `job_id`, a run
  without a `factory_sha`, runs with several different shas, a sha the checkout lacks, or a sha off
  `main` that lacks `621bc9c`. An unknown move is never labelled *after*.

## Cause classes

Each event is put in exactly one class, by the first rule below that its text meets.

| Class | Rule |
| --- | --- |
| stale main or a conflict with main | the brief says the worktree was cut from an older `main`, or `main` moved and conflicts with the work |
| unmerged dependency | the work needs code or data another, not yet merged, ticket delivers |
| a spec main has overtaken | a merged ticket already did what the approved spec says to do, so the spec no longer fits `main` |
| input the sandbox can't reach | the spec relies on text that is only in another issue or a host the sandbox can't read |
| a protected path change | the work needs a change under `.github/` or `factory/` |
| a needed change outside the spec's files or a red main | the work is done but touched a file the spec didn't list, or had to fix a check that was already red on `main` |
| the environment | ports, Docker, a flaky or timing-dependent test outside the change |
| the spec can't be built as written | an acceptance criterion is impossible on what `main` holds |
| undecided from the record | the excerpt is too short to meet any rule above |

## The 12 events #289 quotes

Classified from #289's excerpts alone. "Before by the clock" means the move's time is before the
merge of #264 (2026-12-22 20:58 UTC); only the run's `factory_sha` settles it.

| Event id | Time (UTC) | Issue | Class | Why (from the excerpt) | ADR-155 |
| --- | --- | --- | --- | --- | --- |
| `01a293ae-0fe4-7700-81ec-dfcf747dfc7d` | 12-20 13:39 | job-radar#115 | a needed change outside the spec's files or a red main | "make check is fully green. One test-only change sits outside the spec's file list" | before by the clock |
| `01a293db-e282-7194-8721-2097654e8487` | 12-20 14:29 | job-radar#115 | stale main or a conflict with main | "main moved ahead with #117 and docs/DATABASE.md now conflicts" | before by the clock |
| `01a29462-b510-7d92-90ca-ce18ac680664` | 12-20 16:57 | job-radar#115 | the environment | "accept the green run despite occasional port-5000 clashes" | before by the clock |
| `01a2948e-5a9c-79b1-be80-054a2852b9ca` | 12-20 17:44 | job-radar#131 | the spec can't be built as written | "the merged #125 answer has no per-claim citations, so AC6 … can't be built as written" | before by the clock |
| `01a2949a-848a-7e39-9360-596077d39d42` | 12-20 17:58 | job-radar#72 | unmerged dependency | "needed worker commands and a database migration that the spec assigns to ticket #101" | before by the clock |
| `01a294ad-4f0d-734b-8c55-839b18b3bf34` | 12-20 18:18 | job-radar#128 | stale main or a conflict with main | "the worktree was cut from an older main while other tickets merged" | before by the clock |
| `01a294b3-acdf-748c-95e1-84c8cdfb42bf` | 12-20 18:25 | job-radar#115 | a spec main has overtaken | "Main already merged #126, which created the offer embedding column … so #115's approved spec no longe…" | before by the clock |
| `01a29698-d3c4-7bc3-9537-bcbffc312622` | 12-21 03:15 | job-radar#145 | a needed change outside the spec's files or a red main | "main's own make check failed, so I switched one ingestion test" | before by the clock |
| `01a2a730-65d6-7c00-8478-4516fafa6b62` | 12-24 08:34 | job-radar#396 | undecided from the record | the excerpt says what was committed and stops at "because its tim…" before saying why it stops | after by the clock: not available to the developer |
| `01a2a7b4-9e4e-7354-9c3a-d71b307ac07b` | 12-24 10:59 | job-radar#414 | unmerged dependency | "the large-head test can only pass once #407 (PageReducer) is merged" | after by the clock: not available to the developer |
| `01a2a80d-5004-76b9-b119-66c4c56abe89` | 12-24 12:36 | job-radar#417 | input the sandbox can't reach | "11 of the 18 board addresses are only in issue #412, which I can't reach from the sandbox" | after by the clock: not available to the developer |
| `01a2a89c-1810-7e06-bef9-f2cc2d6c88dc` | 12-24 15:12 | job-radar#445 | a protected path change | "it checks the upload step in .github/workflows/ci.yml, a protected file I may not edit" | after by the clock: not available to the developer |

By class, among these 12 only: stale main or a conflict with main 2, unmerged dependency 2, a spec main
has overtaken 1, input the sandbox can't reach 1, a protected path change 1, a needed change outside the
spec's files or a red main 2, the environment 1, the spec can't be built as written 1, undecided from the
record 1. The 8 events on 12-20 and 12-21 all predate the ADR-155 merge by the clock; whether the VPS ran
it is **not available to the developer**. Of the four on 12-24, #414's unmerged dependency is the class
ADR-155 targets, so if its run was *after*, ADR-155's wait didn't catch it. ADR-155 waits only on
ADR-079 waits and the plan ticket's `depends_on` keys (`DependencyGate`); whether #414 declared #407
either way is **not available to the developer**.

The other 14 of the 26 events (their ids, times, issues, summaries, classes and provenance) are **not
available to the developer**: #289 doesn't list them. The command below prints them with their
summaries; their class is then read from each summary by the rules above.

## The command that fills it in

Run on the VPS in the factory's checkout after `git fetch`. It needs only `python3`, runs with
`python3 -I`, imports only the standard library, opens the log and the sha lists read-only, makes no
network call and writes only into a private `mktemp -d` directory (mode 0700). Everything it matches
on is written into it from #289 by hand, never read from issue text at run time: the judge event's
repo, issue, reason and published minute, the count and the 12 evidence rows.

First the two commit lists, built from the shas the log recorded. Each sha is taken only if it is 40
hex digits, so nothing else from the log reaches `git`. The subshell stops at the first error, and only
its last line writes `lists-ok`. In a shallow clone `git merge-base --is-ancestor` can answer "no"
because its walk stopped at the shallow boundary, which would label an *after* run *before*, so it
stops when `git rev-parse --is-shallow-repository` isn't `false` (run `git fetch --unshallow` first).

```bash
A=621bc9cf147d551d9b06c77563b1a8f419b8fc74
LOG=~/.local/state/factory/events.jsonl
D=$(mktemp -d)
(
  set -eu
  case "$D" in /*) ;; *) exit 1 ;; esac
  test -d "$D"
  # every distinct factory_sha in the log, read-only
  python3 -I - "$LOG" > "$D/shas.txt" <<'PY'
import json, re, sys
seen = set()
with open(sys.argv[1], "r", encoding="utf-8", errors="replace") as f:
    for line in f:
        try:
            e = json.loads(line)
        except (ValueError, RecursionError):
            continue
        v = e.get("factory_sha") if isinstance(e, dict) else None
        v = v.strip().lower() if isinstance(v, str) else ""
        if re.fullmatch(r"[0-9a-f]{40}", v, re.ASCII):
            seen.add(v)
print("\n".join(sorted(seen)))
PY
  : > "$D/after.txt"
  : > "$D/before.txt"
  # a shallow checkout can't prove that a sha lacks ADR-155: stop rather than call it before
  test "$(git rev-parse --is-shallow-repository)" = false
  git cat-file -e "$A^{commit}"
  while read -r sha; do
    [ -n "$sha" ] || continue
    git cat-file -e "$sha^{commit}" 2>/dev/null || continue     # not in this checkout: unknown
    if git merge-base --is-ancestor "$A" "$sha"; then            # contains ADR-155's merge, on main or not
      echo "$sha" >> "$D/after.txt"
      continue
    else
      rc=$?
      [ "$rc" -eq 1 ] || continue                                # git couldn't tell: unknown
    fi
    if git merge-base --is-ancestor "$sha" origin/main; then     # on main and lacks it
      echo "$sha" >> "$D/before.txt"
    fi                                                           # off main and lacks it: unknown
  done < "$D/shas.txt"
  touch "$D/lists-ok"
)
```

Then the replay, only if the lists were built:

```bash
test -n "$D" && test -f "$D/lists-ok" &&
python3 -I - --log "$LOG" --adr-commit "$A" --after "$D/after.txt" --before "$D/before.txt" <<'PY'
import argparse, json, re, sys
from datetime import datetime

# what #289 states, written in by hand (never read from issue text)
JUDGE_REPO, JUDGE_ISSUE = "DanielDziubecki/ai-factory", 289
JUDGE_REASON = "escalation:developer:escalate count 26"
PUBLISHED_MINUTE = "2026-12-25 05:17"     # "as of ... UTC" in #289's body
WINDOW_DAYS, COUNT = 7, 26                # friction.yml window_days; "Count: 26"
STAGE, OUTCOME = "developer", "escalate"  # the fingerprint escalation:developer:escalate
EVIDENCE = [  # #289's evidence table, newest last: id, "MM-dd HH:mm" UTC, repo, issue
    ("01a293ae-0fe4-7700-81ec-dfcf747dfc7d", "12-20 13:39", "DanielDziubecki/job-radar", 115),
    ("01a293db-e282-7194-8721-2097654e8487", "12-20 14:29", "DanielDziubecki/job-radar", 115),
    ("01a29462-b510-7d92-90ca-ce18ac680664", "12-20 16:57", "DanielDziubecki/job-radar", 115),
    ("01a2948e-5a9c-79b1-be80-054a2852b9ca", "12-20 17:44", "DanielDziubecki/job-radar", 131),
    ("01a2949a-848a-7e39-9360-596077d39d42", "12-20 17:58", "DanielDziubecki/job-radar", 72),
    ("01a294ad-4f0d-734b-8c55-839b18b3bf34", "12-20 18:18", "DanielDziubecki/job-radar", 128),
    ("01a294b3-acdf-748c-95e1-84c8cdfb42bf", "12-20 18:25", "DanielDziubecki/job-radar", 115),
    ("01a29698-d3c4-7bc3-9537-bcbffc312622", "12-21 03:15", "DanielDziubecki/job-radar", 145),
    ("01a2a730-65d6-7c00-8478-4516fafa6b62", "12-24 08:34", "DanielDziubecki/job-radar", 396),
    ("01a2a7b4-9e4e-7354-9c3a-d71b307ac07b", "12-24 10:59", "DanielDziubecki/job-radar", 414),
    ("01a2a80d-5004-76b9-b119-66c4c56abe89", "12-24 12:36", "DanielDziubecki/job-radar", 417),
    ("01a2a89c-1810-7e06-bef9-f2cc2d6c88dc", "12-24 15:12", "DanielDziubecki/job-radar", 445),
]
SUMMARY_MAX = 200   # how much of each summary a row shows (HumanBrief stores at most 500)

# ts as whole UTC 100 ns ticks, like Spend.Ts's DateTimeOffset (System.Text.Json writes 0 to 7
# fractional digits). No offset is read as UTC (Spend.Ts: AssumeUniversal). Anything else: None.
TPS, TPD = 10_000_000, 86_400 * 10_000_000
MAX_TICKS = 3_652_059 * TPD - 1
TS = re.compile(r"(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2}):(\d{2})(?:\.(\d{1,7}))?(Z|[+-]\d{2}:\d{2})?", re.ASCII)

def ticks(v):
    m = TS.fullmatch(v) if isinstance(v, str) else None
    if m is None:
        return None
    y, mo, d, h, mi, sec = (int(g) for g in m.groups()[:6])
    try:
        day = datetime(y, mo, d, h, mi, sec).toordinal() - 1
    except ValueError:
        return None
    t = day * TPD + (h * 3600 + mi * 60 + sec) * TPS + int((m.group(7) or "").ljust(7, "0"))
    off = m.group(8)
    if off not in (None, "Z"):
        oh, om = int(off[1:3]), int(off[4:6])
        if om > 59 or oh * 60 + om > 14 * 60:
            return None
        t -= (1 if off[0] == "+" else -1) * (oh * 60 + om) * 60 * TPS
    return t if 0 <= t <= MAX_TICKS else None

def utc(t, fmt="full"):
    day, rest = divmod(t, TPD)
    sec, frac = divmod(rest, TPS)
    d = datetime.fromordinal(day + 1)
    hm = f"{sec // 3600:02d}:{sec % 3600 // 60:02d}"
    if fmt == "minute":
        return f"{d:%Y-%m-%d} {hm}"
    if fmt == "evidence":
        return f"{d:%m-%d} {hm}"
    return f"{d:%Y-%m-%d}T{hm}:{sec % 60:02d}.{frac:07d}Z"

def s(e, key):   # a string field, or None
    v = e.get(key)
    return v if isinstance(v, str) else None

def ts(e):
    return ticks(e.get("ts"))

def issue_of(e):
    v = e.get("issue")
    return v if isinstance(v, int) and not isinstance(v, bool) else None

def has_model(e):   # e["model"] is JsonValue
    return e.get("model") is not None and not isinstance(e.get("model"), (dict, list))

def required_approval(e):   # Metrics.IsRequiredApproval: the two sign-off moves (ADR-128, ADR-160)
    return (s(e, "from_status"), s(e, "stage"), s(e, "outcome"), s(e, "actor")) in (
        ("plan-review", "plan_critic", "approve", "plan_critic"), ("design", "ux_designer", "done", "ux_designer"))

def one_line(v, n):   # control characters out, so a summary can't move the terminal's cursor
    t = " ".join("".join(c if c.isprintable() else " " for c in v).split())
    return t if len(t) <= n else t[: n - 1] + "…"

p = argparse.ArgumentParser(description="replays #289's escalation:developer:escalate window from events.jsonl, read-only")
p.add_argument("--log", required=True)
p.add_argument("--adr-commit", required=True, help="the commit that is the before/after line (printed, not used by git here)")
p.add_argument("--after", required=True, help="shas that contain the ADR-155 line, one per line")
p.add_argument("--before", required=True, help="shas on main that don't, one per line")
a = p.parse_args()

def shas(path):
    with open(path, "r", encoding="utf-8") as f:
        return {line.strip().lower() for line in f if line.strip()}

after, before = shas(a.after), shas(a.before)
print(f"ADR-155 line: {a.adr_commit}")

events, skipped = [], 0
with open(a.log, "r", encoding="utf-8", errors="replace") as f:
    for line in f:
        if not line.strip():
            continue
        try:
            e = json.loads(line)
        except (ValueError, RecursionError):   # RecursionError: nested past the decoder's limit
            skipped += 1
            continue
        if not isinstance(e, dict) or ts(e) is None:   # Spend.Ts null: never in a window
            skipped += 1
            continue
        events.append(e)

# 1. the judge event behind #289's body (FrictionIssues.Event: its ts is the judge's now)
judge = [e for e in events if s(e, "stage") == "judge" and s(e, "repo") == JUDGE_REPO and issue_of(e) == JUDGE_ISSUE
         and s(e, "outcome") in ("friction_opened", "friction_updated") and s(e, "reason") == JUDGE_REASON
         and utc(ts(e), "minute") == PUBLISHED_MINUTE]
if len(judge) != 1:
    sys.exit(f"skipped lines: {skipped}\nthe judge event could not be found: {len(judge)} events match "
             f"{JUDGE_REPO}#{JUDGE_ISSUE}, '{JUDGE_REASON}' at {PUBLISHED_MINUTE} UTC (need exactly 1)")
now = ts(judge[0])
start = now - WINDOW_DAYS * TPD
print(f"judge event {judge[0].get('id')} ({judge[0].get('outcome')}); window ({utc(start)}, {utc(now)}]")
print(f"skipped lines: {skipped}")

# 2. Detectors.Find: no tick waits, no judge events, (now - 7 days, now]; then Escalations: to_status
#    needs-human, outcome not no_output, not a required approval, this (stage, outcome). Any repo, any issue.
kept = [e for e in events if not (s(e, "stage") == "tick" and s(e, "outcome") == "waits") and s(e, "stage") != "judge"]
moves = [e for e in kept if start < ts(e) <= now and s(e, "to_status") == "needs-human" and s(e, "outcome") != "no_output"
         and not required_approval(e) and (s(e, "stage") or "?") == STAGE and (s(e, "outcome") or "?") == OUTCOME]
moves.sort(key=ts)   # stable, as Ordered's OrderBy

# 3. each move's run: the events with a model of the same repo, issue and job_id, at any time, carry
#    the factory_sha (StageRunner). Events of another repo or issue, or without an issue, never do.
runs = {}
for e in kept:
    if s(e, "job_id") and has_model(e) and issue_of(e) is not None:
        runs.setdefault((s(e, "repo"), issue_of(e), s(e, "job_id")), []).append(e)

def sha_of(run):
    v = s(run, "factory_sha")
    v = v.strip().lower() if v and v.strip() else "none"
    return v if v == "none" or re.fullmatch(r"[0-9a-f]{40}", v, re.ASCII) else "malformed"

def provenance(e):
    key = (s(e, "repo"), issue_of(e), s(e, "job_id"))
    if not key[2] or key[1] is None or key not in runs:
        return "not tied to a run", "unknown"
    found = {sha_of(r) for r in runs[key]}
    if len(found) > 1:
        return "several: " + ",".join(sorted(found)), "unknown"
    sha = found.pop()
    side = "after" if sha in after and sha not in before else "before" if sha in before and sha not in after else "unknown"
    return sha, side

def show(v):
    return "-" if v is None else str(v)

evidence_ids = {row[0] for row in EVIDENCE}
print("ts | repo | issue | job_id | factory_sha | provenance | in #289's table | summary")
totals = {"before": 0, "after": 0, "unknown": 0}
for e in moves:
    sha, side = provenance(e)
    totals[side] += 1
    listed = "yes" if s(e, "id") in evidence_ids else "no"
    print(f"{utc(ts(e))} | {show(s(e, 'repo'))} | #{show(issue_of(e))} | {show(s(e, 'job_id'))} | {sha} | {side} | {listed} | "
          f"{one_line(s(e, 'summary') or '(no summary)', SUMMARY_MAX)}")
print("totals by provenance: " + ", ".join(f"{k} {v}" for k, v in totals.items()))
print(f"moves without an issue: {sum(1 for e in moves if issue_of(e) is None)}")

# 4. is this #289's window? the count and the 12 newest moves must be what #289 shows
problems = []
if len(moves) != COUNT:
    problems.append(f"count {len(moves)}, #289 shows {COUNT}")
newest = [(e.get("id"), utc(ts(e), "evidence"), s(e, "repo"), issue_of(e)) for e in moves[-len(EVIDENCE):]]
if newest != EVIDENCE:
    problems.append("the newest 12 moves are not #289's 12 evidence events (id, minute, repo, issue)")
print(f"count: {len(moves)} (#289 shows {COUNT}: {'matches' if len(moves) == COUNT else 'does not match'})")
print("verified: the window matches #289" if not problems else "NOT VERIFIED: " + "; ".join(problems))
PY
```

What it does, in order:

1. **The judge event.** Exactly one event with `stage` `judge`, `repo` `DanielDziubecki/ai-factory`,
   `issue` 289, `outcome` `friction_opened` or `friction_updated`, `reason`
   `escalation:developer:escalate count 26` and a `ts` in the UTC minute 2026-12-25 05:17. With 0 or
   several it stops: "the judge event could not be found: N events match …". Its `ts` is `now`.
2. **The detector's filters**, as above: no tick waits, no judge events, **(now − 7 days, now]**,
   `to_status` `needs-human`, not `no_output`, not a required approval, `stage` `developer` and
   `outcome` `escalate`, any repo and issue. `ts` is parsed into whole UTC 100 ns ticks (as spike 112
   and 149 do), so an event one tick from a bound lands on the right side.
3. **One row per move**, oldest first: `ts`, repo, issue, `job_id`, `factory_sha` (or
   `not tied to a run`, `several: …`, `none`), before/after/unknown, whether #289's table lists it, and
   the summary on one line without control characters, cut to 200 characters. The sha comes from the
   events with a `model` of the same repo, issue and `job_id`, at any time; a run of another repo or
   issue, or without an issue, never supplies it. Then totals by provenance and the moves without an
   issue.
4. **Is this #289's window?** It prints the count and whether it matches 26, and checks the newest 12
   moves against #289's table (id, minute, repo, issue): `verified: the window matches #289` or
   `NOT VERIFIED:` with every difference.

Unparsable lines (including one nested past the decoder's limit, `RecursionError`), lines that aren't a
JSON object and events without a parsable `ts` are skipped and counted in `skipped lines`.

To see one event in full: `grep -F '01a2a89c-1810-7e06-bef9-f2cc2d6c88dc' ~/.local/state/factory/events.jsonl`.

### How the command was checked

With Python 3 and git 2, against hand-written `events.jsonl` files in a temp dir. For the replay the sha
lists were written by hand: `a…a` (40 × `a`) as after, `b…b` as before; `c…c` is in neither. Every log
but one has the judge line `id` `judge-289`, `ts` `2026-12-25T05:17:12.3456784Z`, outcome
`friction_updated` and the reason above, so the window is
`(2026-12-18T05:17:12.3456784Z, 2026-12-25T05:17:12.3456784Z]`. A "run" is a `developer` event with
`model` `m`, a `job_id` and a `factory_sha`; a "move" is a `developer`/`developer`/`escalate` event
`in-dev` → `needs-human` 10 s after it in the same job.

**`baseline`, shaped like #289**: 14 older moves `old0` … `old13` on job-radar#200 … #213 on 12-19
(sha `b…b`, summary "It asks: which option?"), then #289's 12 evidence ids at their minutes and `:30`
seconds, each with its own run at `:20`: sha `b…b` for the eight on 12-20 and 12-21, `a…a` for the four
on 12-24.

| Log | Printed |
| --- | --- |
| `baseline` | 26 rows; the 12 evidence rows marked `yes`; "totals by provenance: before 22, after 4, unknown 0"; "count: 26 (#289 shows 26: matches)"; `verified: the window matches #289` |
| the judge line removed | "the judge event could not be found: 0 events match …", exit 1 |
| a second judge line at `05:17:59Z` | "… 2 events match …", exit 1 |
| a second judge line at `05:18:00Z` (another minute) | as `baseline`: ignored |
| `bad`: `baseline` plus `not json at all`, `[1,2]`, a line of 100 000 `[` then 100 000 `]`, and a move with `ts` null | `skipped lines: 4`, otherwise as `baseline` |
| `edges`: `baseline` plus the moves below | 35 rows, "before 22, after 4, unknown 9", "moves without an issue: 1", "count: 35 (#289 shows 26: does not match)", `NOT VERIFIED: count 35, #289 shows 26; the newest 12 moves are not #289's 12 evidence events …` |

The `edges` moves, each with the row it printed:
- a move on #501 in job `nojob`, which has no run: `not tied to a run`, unknown;
- a move on #502 whose job `two` has runs with `a…a` and `b…b`: `several: a…a,b…b`, unknown;
- a move on #503 whose run has `c…c`: `c…c`, unknown;
- a move without `issue` whose job has a run without `issue` and sha `a…a`: `#-`, `not tied to a run`, unknown;
- a move on #504 whose job's only run is in `DanielDziubecki/other`, sha `a…a`: `not tied to a run`, unknown;
- a move on #505 whose run has no `factory_sha`: `none`, unknown;
- moves at now − 7 days (#506), one tick later (#507), at now (#508) and one tick after now (#509):
  #507 and #508 printed, #506 and #509 not;
- a `system`/`no_output` move on #510: not printed;
- a move on #511 with summary "line1\n" + ESC + "[2Jline2": printed on one line, the newline and ESC as spaces.

**The commit lists**, in throwaway repositories with `main` = pre → ADR → mid → post, a branch
`side` = ADR → off-main-desc and a branch `old` = pre → off-main-no-ADR, `A` set to ADR:
- **Full clone.** The log held those shas (pre, ADR, post, off-main-desc, off-main-no-ADR), a sha the
  repository lacks, the string `$(touch /tmp/s289/pwned)` and a broken line. `after.txt` held ADR, post
  and off-main-desc; `before.txt` only pre; off-main-no-ADR, the missing sha and the string were in
  neither, the file `pwned` was never made, the directory was mode 0700 and `lists-ok` was written.
- **`A` a commit the repository lacks**: stopped at `git cat-file` ("Not a valid object name"), no
  `lists-ok`, so the replay doesn't run.
- **Shallow clone** (`git clone --depth=1`, then `git fetch --depth=1 origin tag adr`): ADR and post are
  both present, yet `git merge-base --is-ancestor ADR post` exits 1. The subshell stopped at the
  `--is-shallow-repository` test with both lists empty and no `lists-ok`.

## Findings

From the 12 events #289 quotes, and nothing else:

- **8 of the 12 predate the ADR-155 merge by the clock.** Three of them are the classes ADR-155
  addresses (two stale main or conflicts, #115 and #128; one unmerged dependency, #72), and one more is
  a spec `main` overtook (#115 at 18:25), which a fresh `main` makes visible but doesn't prevent.
- **The 4 on 12-24 have other causes**: an unmerged dependency the gate may not have known (#414),
  input that exists only in another issue (#417), a protected path (#445) and one undecided (#396).
- **Two escalations are work the developer prompt already allows**: a file outside the spec's list
  (#115 at 13:39) and a protected change (#445). `factory/prompts/developer.md` says "a file outside
  them that the work needs (a test fixture, a helper, a config line) is fine without asking" and "When
  the spec needs a change there (a CI step, a workflow), do everything else and describe that change
  exactly in `protected_changes`".
- How many of the 26 are before or after ADR-155, and the class of the other 14, are **not available
  to the developer**: the command prints them.

Totals over the whole window, from the command (empty until it runs):

| Class | Moves | Before ADR-155 | After | Unknown |
| --- | --- | --- | --- | --- |
| stale main or a conflict with main | | | | |
| unmerged dependency | | | | |
| a spec main has overtaken | | | | |
| input the sandbox can't reach | | | | |
| a protected path change | | | | |
| a needed change outside the spec's files or a red main | | | | |
| the environment | | | | |
| the spec can't be built as written | | | | |
| undecided from the record | | | | |
| **all (the finding's Count, 26)** | | | | |

## Follow-ups

Proposals for Daniel, not applied by this ticket. None changes a threshold, a budget, a transition
rule, a required check or friction.yml; all three are prompt text in `factory/**`, which Daniel changes
himself or through `factory ops --issue 289`.

1. **A protected path change** (#445) — `factory/prompts/developer.md`. The rule exists: "Never touch
   `.github/` or `factory/` … When the spec needs a change there (a CI step, a workflow), do everything
   else and describe that change exactly in `protected_changes` … Daniel adds it to the PR himself."
   It sits after the work order, while step 4 says "never report the work as done while `make check`
   fails" and "escalate". #445 met both: its only red check needed the protected change. The proposal
   is wording and placement, not a new rule: in step 4, say that a check that only the protected
   change can make pass is finished with `protected_changes` and named in `summary`, not escalated. The
   check stays required; the PR stays red until Daniel adds the change.
2. **Input the sandbox can't reach** (#417) — `factory/prompts/refiner.md`. The refiner's spec is the
   developer's only copy of the ticket, and step 9 already asks it to confirm each claim. Proposal: when
   the spec relies on facts that are only in another issue, the refiner copies them into the spec when
   its input holds them, and otherwise raises an `open_questions` entry (`non_critical: false`) asking
   Daniel to paste them. The stop then happens before a developer run is spent.
3. **A needed change outside the spec's files** (#115 at 13:39) — `factory/prompts/developer.md`,
   step 3. The prompt already says such a file "is fine without asking". Proposal: next to "Escalate
   only when the change would alter what the product does beyond the spec", add that a test-only or
   fixture change is never by itself a reason to escalate. #145's changed test on a red `main` is left
   out: switching a test may weaken it (AGENTS.md rule 2), so it stays a question for Daniel.

This document proposes no change to `escalation.min_count`, to `Detectors.Escalations`, or to
excluding any kind of developer escalation from the count.
