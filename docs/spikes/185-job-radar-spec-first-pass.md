# Spike #185: why job-radar's specs are approved first time only 14% of the time

The judge filed `metric:spec_critic_first_pass:DanielDziubecki/job-radar` (#185). In the 7 days up
to 2026-12-20 05:17 UTC, job-radar's "Specs approved first time" was 14% on 37 first spec_critic
verdicts: 5 approvals and 32 that were not approvals. friction.yml `detectors.metrics`
`spec_first_pass_below: 0.3` wants at least 30%. #185 shows 12 of the 32 rows, and each says only
`changes`, with no trace and no reason. This document does six things:
- it says how the code on `main` computes the number;
- it gives a read-only provenance step that marks every verdict as before or after ADR-097's MVP stage brief;
- it gives a read-only replay that rebuilds the judge's snapshot and prints every first verdict with the critic's and the refiner's turn;
- it gives a fetch step that pairs each critique with the exact spec it judged;
- it gives a coding rubric and a tally;
- it says what the record cannot establish.

The developer who wrote this could not read the VPS's `events.jsonl` or job-radar's comments.
Every value that only they hold is written **not available to the developer**, next to the
read-only command that prints it. No number here is estimated.

This spike changed no prompt, schema, threshold, budget, detector, script or code. Nothing under
`factory/`, `src/`, `scripts/`, `tests/` or `products/` changed. The only file it adds is this one.
Merging it must not close #185: closing it is a non-goal, so the PR refers to #185 without a
closing keyword.

## How "14% on 37" and "count 32" are computed

**(a) Which events.** `Detectors.Find` (`src/Factory.Core/Friction/Detectors.cs`) drops the tick's
journaled waits (`EventReader.IsWait`: `stage` `tick`, `outcome` `waits`) and every event with
`stage` `judge` (`Detectors.JudgeStage`). It passes the whole remaining log, not the window, to
`Detectors.MetricLimits`. `MetricLimits` keeps the events whose `issue` is an integer above 0 and
whose `repo` is not empty, and groups them by `repo`. For each repo it sorts the **full history** with
`OrderBy(e => Spend.Ts(e))`. This is a stable sort: ties keep log order, and a missing `ts` comes
first. It then calls `Metrics.Window(events, [], from, now)` with `from = now − window_days`
(7, friction.yml).

**(b) The share** (`src/Factory.Core/Ui/Metrics.cs`, `Metrics.Window` step 1, "first pass").
`Window` groups the events per issue (`Key`: `repo#issue`; each list keeps the sorted order). For
each issue it takes the **first** event that `Metrics.Decision(e, "spec_critic")` accepts. That event
has `stage` `spec_critic`, no `model`, and `outcome` `approve`, `changes`, `escalate` or `rounds_out`
(`IssueStage.RoundsOutOutcome`). The issue counts only when that first verdict's `ts` is in
**[from, now)** (`In`: `t >= from && t < to`). An issue whose first verdict came before the window
is left out, even when a later verdict falls inside it. A verdict at exactly `from` counts, and one at
`now` does not. `passed` counts the firsts whose outcome is `Tick.Approved` (`src/Factory.Core/Stages/Tick.cs`, the
constant `"approve"`). **So
`escalate` and `rounds_out` count as not approved**, just as `changes` does. The share is
`Share(5, 37)` = 0.1351, below 0.3. It is shown as `(5/37).ToString("0%")` = `14%`, and the
sample of 37 is at least `min_sample` (10).

**(c) The evidence and the count.** `Metrics.Against(events, "spec_critic_first_pass", from, now)`
returns the same first verdicts that are in the window and not `approve`. They come issue by
issue, in the order each issue first appears in the sorted history. `Detectors.Ordered` then sorts
them by `ts` (stable again), and `Finding.Count` is their number: **32 = 37 − 5**.
`FrictionIssues.Body` (`src/Factory.Core/Friction/FrictionIssues.cs`) prints the last
`evidence_max` (12) with `TakeLast`. On a tie in `ts`, the issue that appears first in the sorted
history comes first, whatever the log order of the two verdicts (checked below). `FrictionIssues.Event`
writes one judge event per issue it opens or updates. Its `ts` is the judge's `now`, and its
`reason` is `metric:spec_critic_first_pass:DanielDziubecki/job-radar count 32`.

**(d) Why the rows say nothing more.** The verdict event is written by `IssueStage.ApplyAsync`
(`src/Factory.Core/Stages/IssueStage.cs`). It is a `StageEvent` with `stage`, `actor`, `outcome`,
`from_status`, `to_status` and sometimes `summary`. It has **no `model` and no `trace_id`**, so
`Detectors.ToEvidence` leaves #185's trace column empty. It has **no findings** and **no
`factory_sha`** of its own (`EventLog` stamps only `job_id` and `started_by`). The critic's
model, `factory_sha` and `fallback_from` are on the spec_critic **run** event that shares its
`job_id` (`StageRunner`). The findings exist only in the `## Critique:` comment on the job-radar
issue (`OutputMarkdown.Critique`). That comment is rendered for approvals too: `## Critique:
approved` with its table, or `No findings.`.

**(e) How a comment is tied to its turn** (`src/Factory.Core/GitHub/PostedComment.cs`).
`PostedComment.Turn` is the issue's number of events with a `to_status`, excluding `stage`
`status_repair`, counted over the whole log as it is when the stage posts. `PostedComment.Marker(role,
issue, turn)` is `<!-- factory:post <role> issue=N turn=T -->`. `PostedComment.Find` takes the **last**
comment by the factory's login (case-insensitive) that contains the marker. A marker in anyone
else's comment counts for nothing. **`ApplyAsync` posts the comment before it appends its move
event**, so a comment's turn counts only the moves before its own:
- the critique of a verdict carries `T_c` = the number of such events before the verdict event;
- the spec it judged carries `T_r` = the number before the refiner's `refining → critique` move.

factory/config/transitions.yml has `{from: refining, to: critique, by: refiner, on: done}` as the
only refiner move that posts a spec (`## Spec`, `OutputMarkdown.Spec`). A refiner `escalate` goes to
`needs-human` and posts a question, not a spec. The spec a first verdict judged is therefore the
one posted by the **latest** refiner event before it on the same issue with `outcome` `done`,
`from_status` `refining` and `to_status` `critique`. With no such event the spec is `unmatched`.

## The MVP anchor

ADR-097 (docs/DECISIONS.md) gave an MVP's judges a narrower meaning of blocker and major. On the
input side, `src/Factory.Cli/StageCommand.cs` adds `product.StageBrief()` to every stage's inputs.
`ProductRegistration.StageBrief` (`src/Factory.Core/Stages/ProductRegistration.cs`) returns the MVP brief
only when `Stage` is `Mvp`. `Stage` is parsed from `products/<name>/sandbox.env` `STAGE`, with the
value's double quotes stripped (`Trim('"')`): `STAGE="mvp"` on `main` is `Mvp`. The anchor is the
commit that added the call site, `git log -S StageBrief -- src/Factory.Cli/StageCommand.cs`:
**`48c5dddc548bacbe6d4439cd32da1a0becd1aa56`** (2026-12-19 16:33:47 UTC, "products: an MVP stage whose
judges keep a round for what matters, and whose loops end at the merge gate (ADR-097)"). The same
commit adds `STAGE="mvp"` to products/job-radar/sandbox.env and changes factory/prompts/spec-critic.md.
It reached `main` with the merge of PR #174, **`e222560834f93b70817e625f82289fe1a2310f5d`**
(2026-12-19 16:41:32 UTC), inside #185's window. #185's last four evidence rows (16:56 to 21:24) are
after that merge by the clock. A verdict's mark comes from the sha its run recorded, though, never
from the clock: a merge reaches the live factory only when the VPS checkout is pulled.

A verdict's mark:
- **mvp-live**: its spec_critic run (same `repo`, `issue` and `job_id`, with a `model`) recorded
  exactly one distinct `factory_sha`. That sha contains the anchor (`git merge-base
  --is-ancestor`), and its `products/job-radar/sandbox.env` has `STAGE` equal to `mvp` once the
  quotes are stripped;
- **before-mvp**: that sha is on `main` and fails either test;
- **unknown**: no `job_id`, no such run, no or several shas, a sha the checkout doesn't have, or a
  sha off `main` that fails a test. When git can't answer (an error, not a "no"), step 1 stops
  instead of guessing a mark.

Whether the VPS actually ran each verdict's code with the brief is **not available to the
developer**: the steps below print it.

## Step 1: provenance (read-only git)

Run it in the factory checkout on the VPS after `git fetch`. It uses only `git rev-parse`,
`git log`, `git cat-file`, `git merge-base --is-ancestor` and `git show <sha>:products/job-radar/sandbox.env`.
It writes only inside a new private directory from `mktemp -d` (mode 0700). Only 40-hex shas taken
from the log reach `git`. The subshell runs under `set -eu` and stops at the first error, before it
writes `lists-ok`:
- on a shallow checkout, where `--is-ancestor` can answer "no" at the shallow boundary;
- when `origin/main` doesn't resolve to a commit. It is resolved once, up front, so a missing
  `main` can never read as "not on main";
- when the anchor can't be found or isn't a commit;
- when `git merge-base --is-ancestor` exits with anything but 0 (yes) or 1 (no). A git error is
  never taken as "no";
- when a tree lookup fails. Whether `products/job-radar/sandbox.env` exists at a sha is decided by
  reading the sha's trees one level at a time with `git cat-file -p` (root, `products`,
  `job-radar`), each listing written to a file first. A failed `git cat-file` stops the step. Only
  a listing that was read and has no such entry is a **confirmed absent** path. A lookup error is
  never taken as "absent", so it can't leave an empty `STAGE` and put the sha in `before.txt`;
- when `git show` fails for a sandbox.env that the sha's tree lists. The blob is written to a file
  first and parsed only after `git show` succeeded, so a failed `git show` can't hide behind a
  successful `awk` and leave an empty `STAGE`.

A sha the checkout doesn't have (`git rev-parse --verify --quiet <sha>^{commit}` finds nothing) goes
to `unknown.txt`. A sha whose tree confirmably has no job-radar sandbox.env has no `STAGE`, so it
fails the mvp test. The replay runs only when `lists-ok` exists. `STAGE` is read the way `ProductRegistration.Load`
(`src/Factory.Core/Stages/ProductRegistration.cs`) reads it: each line trimmed, comments and blank
lines skipped, the last `STAGE=` line wins, and the value's surrounding double quotes are stripped
(`Trim('"')`).
```bash
cd ~/ai-factory      # the factory's checkout on the VPS (any full clone of DanielDziubecki/ai-factory)
LOG=~/.local/state/factory/events.jsonl
D=$(mktemp -d)
(
  set -eu
  case "$D" in /*) ;; *) exit 1 ;; esac
  test -d "$D"
  # a shallow checkout can't prove that a sha lacks the anchor: stop rather than call it before-mvp
  test "$(git rev-parse --is-shallow-repository)" = false
  # main, resolved once: without it no sha can be called before-mvp
  M=$(git rev-parse --verify --quiet 'origin/main^{commit}')
  printf '%s\n' "$M" | grep -Eqx '[0-9a-f]{40}'
  # the anchor: the commit on main that added the StageBrief call site (the oldest one git log -S names)
  git log --format=%H -S StageBrief "$M" -- src/Factory.Cli/StageCommand.cs > "$D/anchor.txt"
  A=$(tail -n 1 "$D/anchor.txt")
  printf '%s\n' "$A" | grep -Eqx '[0-9a-f]{40}'
  git cat-file -e "$A^{commit}"
  # every distinct factory_sha in the log, read-only; only 40-hex values reach git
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
  : > "$D/mvp.txt"
  : > "$D/before.txt"
  : > "$D/unknown.txt"
  # 0 is yes and 1 is no; any other exit is a git error, and it stops the step
  ancestor() { rc=0; git merge-base --is-ancestor "$1" "$2" || rc=$?; [ "$rc" -le 1 ] || exit 1; return "$rc"; }
  while read -r sha; do
    [ -n "$sha" ] || continue                                       # an empty log gives one empty line
    printf '%s\n' "$sha" | grep -Eqx '[0-9a-f]{40}'
    if ! git rev-parse --verify --quiet "$sha^{commit}" > /dev/null; then
      echo "$sha" >> "$D/unknown.txt"; continue                      # not in this checkout: unknown
    fi
    # STAGE at that sha, as ProductRegistration reads it: trimmed line, last STAGE wins, quotes stripped
    # does products/job-radar/sandbox.env exist? walk the trees; a git error stops, only a read listing proves absence
    stage=; found=yes; tree="$sha^{tree}"
    for step in "products tree" "job-radar tree" "sandbox.env blob"; do
      set -- $step
      git cat-file -p "$tree" > "$D/tree.txt" || exit 1          # a lookup error, not an absent path
      awk -F '\t' -v n="$1" '$2 == n { split($1, a, " "); print a[2], a[3] }' "$D/tree.txt" > "$D/entry.txt"
      t=; o=; read -r t o < "$D/entry.txt" || true
      if [ "$t" != "$2" ]; then found=no; break; fi                # confirmed: no such entry of that type
      printf '%s\n' "$o" | grep -Eqx '[0-9a-f]{40}'
      tree=$o
    done
    if [ "$found" = yes ]; then
      git show "$sha:products/job-radar/sandbox.env" > "$D/sandbox.env"   # a failure stops the step here
      stage=$(awk '
        { sub(/^[ \t\r]+/, ""); sub(/[ \t\r]+$/, "") }
        /^#/ || $0 == "" { next }
        index($0, "=") && substr($0, 1, index($0, "=") - 1) == "STAGE" {
          v = substr($0, index($0, "=") + 1); gsub(/^"+|"+$/, "", v); s = v }
        END { print s }' "$D/sandbox.env")
    fi
    if ancestor "$A" "$sha" && [ "$stage" = mvp ]; then
      echo "$sha" >> "$D/mvp.txt"                                    # contains the anchor, on main or not
    elif ancestor "$sha" "$M"; then
      echo "$sha" >> "$D/before.txt"                                 # on main and fails a test
    else
      echo "$sha" >> "$D/unknown.txt"                                # off main and fails a test
    fi
  done < "$D/shas.txt"
  touch "$D/lists-ok"
)
echo "lists in $D"; test -f "$D/lists-ok" && echo "lists-ok" || echo "stopped: no lists-ok"
```

It leaves `$D/mvp.txt` (the mvp-live shas), `$D/before.txt` (the before-mvp shas) and
`$D/unknown.txt`. A sha in none of them is unknown too. Which shas the VPS's log holds, and how
many land in each list, is **not available to the developer**.

## Step 2: the replay

Run it right after step 1, in the same shell (it needs `$D` and `$LOG`). It needs only `python3`
(checked with 3.12) and runs with `python3 -I`, standard library only. It opens the log and the two
sha lists read-only, and it has no subprocess, socket, network or file-write call. Its output goes
to `$D/replay.txt` through the shell's redirection. Every value it matches on is written into it from
#185 by hand, never read from issue text at run time: the judge's repo, issue, fingerprint, count
and published minute; the product; 37, 5 and 14%; and the 12 evidence ids with their issues, in
#185's order.

Its checks, in order. The first that fails stops the replay with exit status 1 and one line on
stdout starting `the historical snapshot could not be verified:`. Nothing is printed before every
check has passed, so a late mismatch (the evidence order, say) leaves that one line and no judge
line and no table. The shell block prints the file to stdout, and nothing else: it writes
`replay exit status <n>` to **stderr** and returns that status, so a rejected replay never reads as
success and its stdout stays the one diagnostic line.
0. **Reading the inputs**, as `EventReader.All` does: blank lines, invalid JSON and the
   `NaN`/`Infinity` constants are skipped. A valid line past one of Python's decoder limits stops
   the replay (spike #150's rule). A log or sha list that can't be opened or read, a log that isn't
   valid UTF-8, and a sha list that isn't ASCII stop it with the same one-line diagnostic, never a
   traceback. A line in the sha lists that isn't 40 hex digits stops it too, and so does a sha that
   is in both lists.
1. **The judge event.** Exactly one event with `stage` `judge`, `repo` `DanielDziubecki/ai-factory`,
   `issue` 185, `outcome` `friction_opened` or `friction_updated`, `reason`
   `metric:spec_critic_first_pass:DanielDziubecki/job-radar count 32`, and a `ts` in the minute
   `2026-12-20 05:17` UTC. Its `ts` is `now`.
2. **Timestamps.** Every job-radar event with a `ts` that is present and not null must parse at
   full 100 ns precision (spike #112's parser), before any filter. Otherwise the replay stops rather
   than guess its place in `Spend.Ts`'s order.
3. **The aggregates.** It rebuilds (a) to (c) above and needs 37 first verdicts and 5 approved. It
   needs the share shown as `14%` (.NET `0%`: 15 significant digits, half away from zero), both as is
   and after `Math.Round(…, 4)`. It needs 32 that are not approved.
4. **The evidence.** The last 12 of the 32, in `Against`-then-`Ordered` order, must be #185's 12
   ids on #185's 12 issues, in order. The first mismatch is named.

`verified` means only that the replay matched #185's aggregates and its 12 published rows. The
other 20 rows and every mark are the replay's own: #185 publishes neither, and the line after
`verified` says so.

It then prints **all 37 first verdicts** in time order, one `row | …` line each:
- the event id, `ts`, job-radar issue, outcome and `job_id`;
- `T_c`, the critic's turn: the number of the issue's events with a `to_status` (excluding
  `status_repair`) that come **before the verdict in the log**;
- `T_r`, the refiner's turn: the same count before the matching `refining → critique` `done` move,
  or `unmatched`;
- the `model`, `factory_sha` and `fallback_from` of the spec_critic run in the same `job_id` (`-`
  when absent);
- the mark;
- `against` `yes` for the 32 that count against the share.

A summary gives approved, total and the share per mark. The `all` line is 5 of 37.

The turns are counted in **log order** over every event of the issue, because that is the log
`PostedComment.Turn` read when the comment was posted. Status repairs don't count. A tick wait or a
judge-stage event never has a `to_status`, so leaving them out changes nothing.

```bash
test -n "$D" && test -f "$D/lists-ok" && {
rc=0
python3 -I - --log "$LOG" --mvp "$D/mvp.txt" --before "$D/before.txt" > "$D/replay.txt" <<'PY' || rc=$?
import argparse, json, re, sys
from datetime import datetime
from decimal import Decimal, ROUND_HALF_UP, localcontext

# what #185 states, written in by hand (never read from issue text)
JUDGE_REPO, JUDGE_ISSUE = "DanielDziubecki/ai-factory", 185
FINGERPRINT, COUNT = "metric:spec_critic_first_pass:DanielDziubecki/job-radar", 32
PUBLISHED_MINUTE = "2026-12-20 05:17"          # "as of ... UTC" in #185's body
REPO, WINDOW_DAYS = "DanielDziubecki/job-radar", 7   # the product; friction.yml window_days
FIRSTS, APPROVED, SHARE = 37, 5, "14%"
EVIDENCE = [   # #185's 12 evidence rows (id, job-radar issue), newest last: FrictionIssues.Body TakeLast(evidence_max)
    ("01a28ddc-cf66-7d32-9374-7680e82399cd", 62), ("01a28de0-ac64-74b6-b9f3-c41fb8a2f9cb", 63),
    ("01a28eaa-80c0-7735-be06-daeca8c4dfed", 77), ("01a28eab-24ef-7e83-a3f4-5f5087c628fa", 64),
    ("01a28eaf-987e-7aa8-9d8b-8ac5aeb01e66", 81), ("01a28f0b-d9af-7467-ac9b-933909ed1923", 88),
    ("01a28f2c-2b90-7bc4-aa2d-f6ab00074a6a", 68), ("01a28f2e-31d8-7c2d-8882-a8954026e5db", 65),
    ("01a28f3c-3d66-7be1-8c84-2289e196f18d", 69), ("01a28f76-e4e8-7fc7-bbfd-d1087b4c02d3", 83),
    ("01a29013-e11f-7b1f-a244-de28c1cfd780", 66), ("01a29031-0341-7c0e-9f8a-47f1e4c60595", 72)]
DECISIONS = ("approve", "changes", "escalate", "rounds_out")   # Metrics.Decision; IssueStage.RoundsOutOutcome
SHA = re.compile(r"[0-9a-f]{40}", re.ASCII)

TICKS_PER_SECOND, TICKS_PER_DAY = 10_000_000, 86_400 * 10_000_000
MAX_TICKS = 3_652_059 * TICKS_PER_DAY - 1
TS = re.compile(r"(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2}):(\d{2})(?:\.(\d{1,7}))?(Z|[+-]\d{2}:\d{2})", re.ASCII)

def ticks(s):   # ts as whole UTC 100 ns ticks (spike #112's parser), or None
    m = TS.fullmatch(s) if isinstance(s, str) else None
    if m is None:
        return None
    y, mo, d, h, mi, sec = (int(g) for g in m.groups()[:6])
    try:
        day = datetime(y, mo, d, h, mi, sec).toordinal() - 1
    except ValueError:
        return None
    t = day * TICKS_PER_DAY + (h * 3600 + mi * 60 + sec) * TICKS_PER_SECOND + int((m.group(7) or "").ljust(7, "0"))
    if m.group(8) != "Z":
        oh, om = int(m.group(8)[1:3]), int(m.group(8)[4:6])
        if om > 59 or oh * 60 + om > 14 * 60:
            return None
        t -= (1 if m.group(8)[0] == "+" else -1) * (oh * 60 + om) * 60 * TICKS_PER_SECOND
    return t if 0 <= t <= MAX_TICKS else None

def utc(t, minute=False):
    day, rest = divmod(t, TICKS_PER_DAY)
    sec, frac = divmod(rest, TICKS_PER_SECOND)
    date = datetime.fromordinal(day + 1).strftime("%Y-%m-%d")
    if minute:
        return f"{date} {sec // 3600:02d}:{sec % 3600 // 60:02d}"
    return f"{date}T{sec // 3600:02d}:{sec % 3600 // 60:02d}:{sec % 60:02d}.{frac:07d}Z"

def stop(why):   # the only line on stdout, and exit status 1: no judge line, no table
    print("the historical snapshot could not be verified: " + why)
    sys.exit(1)

def text(v):   # JsonNode?.ToString(): a string as is, other values as JSON
    return None if v is None else v if isinstance(v, str) else json.dumps(v)

def scalar(v):  # `is JsonValue`: present, not JSON null, not an object or array
    return v is not None and not isinstance(v, (dict, list))

def issue_of(e):   # TryGetValue<int>: an integral JSON number in int32
    v = e.get("issue")
    return v if isinstance(v, int) and not isinstance(v, bool) and -2**31 <= v < 2**31 else None

def decision(e):   # Metrics.Decision(e, "spec_critic"): no model, one of the four verdicts
    return text(e.get("stage")) == "spec_critic" and e.get("model") is None and text(e.get("outcome")) in DECISIONS

def is_turn(e):    # PostedComment.Turn counts it: a to_status, not a status repair
    return scalar(e.get("to_status")) and text(e.get("stage")) != "status_repair"

def shown(x):      # .NET x.ToString("0%"): 15 significant digits, x 100, half away from zero
    with localcontext() as c:
        c.prec = 400
        return str(Decimal(f"{x:.15g}").scaleb(2).quantize(Decimal(1), rounding=ROUND_HALF_UP)) + "%"

def round4(x):     # .NET Math.Round(x, 4), half to even
    return round(x * 10000.0) / 10000.0

class Constant(Exception):
    pass

def no_constant(c):   # System.Text.Json rejects NaN and Infinity: the line is skipped
    raise Constant(c)

def shas(path):
    try:
        with open(path, "r", encoding="ascii") as f:
            out = {line.strip() for line in f if line.strip()}
    except (OSError, UnicodeDecodeError) as x:   # unreadable or not ASCII: the same one-line diagnostic
        stop(f"{path} could not be read ({type(x).__name__})")
    bad = [s for s in out if not SHA.fullmatch(s)]
    if bad:
        stop(f"{path} holds a line that is not a 40-hex sha")
    return out

ap = argparse.ArgumentParser()
ap.add_argument("--log", required=True)
ap.add_argument("--mvp", required=True)
ap.add_argument("--before", required=True)
args = ap.parse_args()
MVP, BEFORE = shas(args.mvp), shas(args.before)
if MVP & BEFORE:
    stop("a sha is in both commit lists")

LINE, TSK = "\0line", "\0ts"
events = []
# EventReader.All: blank lines and lines JsonNode.Parse rejects are skipped; a decoder limit on valid JSON stops
try:   # an unreadable log or a byte that isn't UTF-8 stops with the same one-line diagnostic, never a traceback
    with open(args.log, "r", encoding="utf-8") as f:
        for n, line in enumerate(f, 1):
            if not line.strip():
                continue
            try:
                e = json.loads(line, parse_constant=no_constant)
            except (json.JSONDecodeError, Constant):
                continue
            except ValueError:
                stop(f"line {n} could not be decoded safely, so the record is unknown")
            if isinstance(e, dict):
                e[LINE] = n
                events.append(e)
except UnicodeDecodeError:
    stop("the log is not valid UTF-8, so the record is unknown")
except OSError as x:
    stop(f"the log could not be read ({type(x).__name__})")

# 1. the judge event that wrote the body #185 shows (FrictionIssues.Event: its ts is the judge's `now`)
judge = [e for e in events if text(e.get("stage")) == "judge" and text(e.get("repo")) == JUDGE_REPO and issue_of(e) == JUDGE_ISSUE
         and text(e.get("outcome")) in ("friction_opened", "friction_updated")
         and text(e.get("reason")) == f"{FINGERPRINT} count {COUNT}"
         and ticks(e.get("ts")) is not None and utc(ticks(e.get("ts")), True) == PUBLISHED_MINUTE]
if len(judge) != 1:
    stop(f"{len(judge)} judge events match {JUDGE_REPO}#{JUDGE_ISSUE}, '{FINGERPRINT} count {COUNT}' at {PUBLISHED_MINUTE} UTC (need exactly 1)")
now = ticks(judge[0]["ts"])
start = now - WINDOW_DAYS * TICKS_PER_DAY

# 2. every event of the product, before any filter: a ts that is present and not null must parse
for e in events:
    if text(e.get("repo")) != REPO:
        continue
    e[TSK] = None if e.get("ts") is None else ticks(e.get("ts"))
    if e.get("ts") is not None and e[TSK] is None:
        stop(f"the ts of event {text(e.get('id'))} (line {e[LINE]}) doesn't parse, so its place in Spend.Ts's order is unknown")

# 3. Detectors.Find drops waits and judge-stage events; MetricLimits keeps the repo's issues > 0 and sorts by Spend.Ts (stable, null first)
mine = [e for e in events if text(e.get("repo")) == REPO
        and not (text(e.get("stage")) == "tick" and text(e.get("outcome")) == "waits")
        and text(e.get("stage")) != "judge" and (issue_of(e) or 0) > 0]
mine.sort(key=lambda e: (0, 0) if e[TSK] is None else (1, e[TSK]))
issues = {}   # Metrics.Window / Against: GroupBy keeps the order each issue first appears in
for e in mine:
    issues.setdefault(issue_of(e), []).append(e)
firsts = []
for rows in issues.values():
    e = next((x for x in rows if decision(x)), None)        # FirstOrDefault(Decision)
    if e is not None and e[TSK] is not None and start <= e[TSK] < now:   # In: [from, now)
        firsts.append(e)
approved = sum(1 for e in firsts if text(e.get("outcome")) == "approve")
against = [e for e in firsts if text(e.get("outcome")) != "approve"]   # Metrics.Against, issue by issue
order = sorted(against, key=lambda e: e[TSK])                          # Detectors.Ordered: stable by ts

# 4. the checks, first mismatch wins
if len(firsts) != FIRSTS:
    stop(f"the window holds {len(firsts)} first verdicts, #185 shows {FIRSTS}")
if approved != APPROVED:
    stop(f"{approved} of them approved, #185 implies {APPROVED} (37 - 32)")
if shown(approved / len(firsts)) != SHARE or shown(round4(approved / len(firsts))) != SHARE:
    stop(f"the share shows as {shown(approved / len(firsts))}, #185 shows {SHARE}")
if len(order) != COUNT:
    stop(f"{len(order)} first verdicts count against it, #185 shows {COUNT}")
for n, (e, (want, issue)) in enumerate(zip(order[-len(EVIDENCE):], EVIDENCE), 1):
    if text(e.get("id")) != want or issue_of(e) != issue:
        stop(f"evidence row {n} is {text(e.get('id'))} on #{issue_of(e)}, #185 shows {want} on #{issue}")
# nothing is printed before this point: a mismatch above leaves only the stop line
print(f"judge event {text(judge[0].get('id'))} ({text(judge[0].get('outcome'))}); window [{utc(start)}, {utc(now)})")
print(f"verified: {len(firsts)} first verdicts, {approved} approved ({SHARE}), {len(order)} against, the 12 evidence ids in order")
print(f"only the aggregates and the last {len(EVIDENCE)} ids are checked: the other {len(order) - len(EVIDENCE)} rows and every mark are this replay's")

# 5. turns, from the whole log in file order (PostedComment.Turn read the log as it was when the comment was posted)
def turn_before(e):
    return sum(1 for x in events if x[LINE] < e[LINE] and text(x.get("repo")) == REPO and issue_of(x) == issue_of(e) and is_turn(x))

def refiner_move(v):   # the latest refining -> critique `done` move by the refiner on the issue before the verdict
    moves = [x for x in events if x[LINE] < v[LINE] and text(x.get("repo")) == REPO and issue_of(x) == issue_of(v)
             and text(x.get("stage")) == "refiner" and text(x.get("outcome")) == "done"
             and text(x.get("from_status")) == "refining" and text(x.get("to_status")) == "critique"]
    return moves[-1] if moves else None

def run_of(v):   # the spec_critic runs (a model) of the verdict's job, same repo and issue, logged at any time
    job = text(v.get("job_id"))
    if not job:
        return [], "unknown"
    runs = [x for x in events if text(x.get("repo")) == REPO and issue_of(x) == issue_of(v) and text(x.get("job_id")) == job
            and text(x.get("stage")) == "spec_critic" and scalar(x.get("model"))]
    found = {text(x.get("factory_sha")) for x in runs}
    sha = found.pop() if len(found) == 1 else None
    if sha is None or not SHA.fullmatch(sha):
        return runs, "unknown"
    return runs, "mvp-live" if sha in MVP else "before-mvp" if sha in BEFORE else "unknown"

print("row | event | ts | issue | outcome | job_id | T_c | T_r | model | factory_sha | fallback_from | mark | against")
marks = {"mvp-live": [0, 0], "before-mvp": [0, 0], "unknown": [0, 0]}
for v in sorted(firsts, key=lambda e: e[TSK]):
    r = refiner_move(v)
    runs, mark = run_of(v)
    last = runs[-1] if runs else {}
    marks[mark][1] += 1
    marks[mark][0] += text(v.get("outcome")) == "approve"
    cells = [text(v.get("id")), utc(v[TSK]), str(issue_of(v)), text(v.get("outcome")), text(v.get("job_id")) or "-",
             str(turn_before(v)), "unmatched" if r is None else str(turn_before(r)),
             text(last.get("model")) or "-", text(last.get("factory_sha")) or "-", text(last.get("fallback_from")) or "-",
             mark, "no" if text(v.get("outcome")) == "approve" else "yes"]
    print("row | " + " | ".join("".join(" " if c < " " or c == "|" else c for c in s) for s in cells))
print("mark | approved | total | share")
for mark, (a, t) in marks.items():
    print(f"{mark} | {a} | {t} | {'-' if t == 0 else shown(a / t)}")
print(f"all | {sum(a for a, _ in marks.values())} | {sum(t for _, t in marks.values())} | {shown(approved / len(firsts))}")
PY
cat "$D/replay.txt"; echo "replay exit status $rc" >&2; test "$rc" -eq 0
}
```

The 37 rows, the marks and the per-mark shares are **not available to the developer**.

## Step 3: fetch the comments and pair each critique with its spec

This step reads GitHub, so it needs `gh` logged in with read access to `DanielDziubecki/job-radar`.
It also needs the factory's GitHub login in the shell variable `FACTORY_LOGIN`, set by hand on its
own line before the block (for example `FACTORY_LOGIN=` followed by the login #185's comments
show, `ddagents-ai`). The block only reads it and never assigns it, so it doesn't hard-code the
login, and it stops when the variable is unset. Before any `gh` call it checks the whole value
against one rule, GitHub's: 1 to 39 characters, ASCII letters and digits, hyphens only singly and
between two of them (`RepoWriters.GitHubLogin` in `src/Factory.Core/GitHub/RepoWriters.cs`). A
value with a newline, a space or a shell character fails the same test. It runs only after a
`verified` replay. The issue numbers come only from the replay's own `row` lines, and each is
checked as an integer before it reaches `gh`. Issue text never reaches a shell. The comment bodies
are written to files by `gh` and are only parsed afterwards.

```bash
(
  set -eu
  export LC_ALL=C
  : "${FACTORY_LOGIN:?set FACTORY_LOGIN to the factory login first}"
  # GitHub's login rule on the whole value, length included, before anything else
  if [ "${#FACTORY_LOGIN}" -gt 39 ] || ! [[ $FACTORY_LOGIN =~ ^[A-Za-z0-9]+(-[A-Za-z0-9]+)*$ ]]; then
    echo "stopped: FACTORY_LOGIN is not a GitHub login" >&2; exit 1
  fi
  test -f "$D/lists-ok" && test -f "$D/replay.txt"
  grep -q '^verified: ' "$D/replay.txt"
  mkdir -m 700 "$D/gh"
  # the issue numbers: only the replay's printed rows, each checked as an integer
  python3 -I - "$D/replay.txt" > "$D/issues.txt" <<'PY'
import re, sys
seen = []
for line in open(sys.argv[1], encoding="utf-8"):
    c = line.rstrip("\n").split(" | ")
    if c[0] == "row" and c[1] != "event" and re.fullmatch(r"[1-9][0-9]{0,9}", c[3], re.ASCII) and c[3] not in seen:
        seen.append(c[3])
print("\n".join(seen))
PY
  while read -r n; do
    case "$n" in ''|*[!0-9]*) exit 1 ;; esac
    gh issue view "$n" --repo DanielDziubecki/job-radar --json comments > "$D/gh/$n.json"
  done < "$D/issues.txt"
  touch "$D/gh-ok"
)
```

Then the pairing, standard library only, `python3 -I`. For each of the 37 rows:
- the **critique** is the factory-authored comment (the login, case-insensitive) that carries
  exactly `<!-- factory:post spec_critic issue=N turn=T_c -->` and a line starting `## Critique: `;
- the **spec** is the factory-authored comment that carries exactly
  `<!-- factory:post refiner issue=N turn=T_r -->` and a `## Spec` line.

When two factory comments carry the marker, the **last** one is taken, as `PostedComment.Find`
does. The statuses are mutually exclusive, and the first that applies wins:
- `unmatched`: `T_r` is `unmatched` (no `refining → critique` `done` move before the verdict);
- `missing`: no comment at all carries the marker;
- `ambiguous`: the marker appears only in comments by other authors, or the factory's last comment
  with it doesn't have the expected heading. A critique that has neither a findings table nor
  `No findings.` is ambiguous too;
- `matched`: both sides found. A matched critique that says `No findings.` is matched with zero
  findings, which is not the same as missing.

The findings section is read only where `OutputMarkdown.Critique` puts it: the first non-blank line
after the `## Critique:` heading and the optional `> **In short:**` brief. If that line is
`No findings.`, the critique has zero findings. If it is the `| Severity | Finding | Suggestion |`
header followed by the `| --- |` rule, the table's rows are parsed into severity, finding and
suggestion. Anything else is ambiguous. Text further down the comment, such as an escalation's
`## Question:` and its options, is never searched, so a `No findings.` line there can't hide a
real table. `OutputMarkdown.Cell` has already turned any `|` in the
text into `/`. Each finding gets the id `<issue>-F<k>`. Every matched pair is saved, with both
bodies, as a read-only `pair-<issue>.json` for inspection, and all 37 go into `pairs.json`.

```bash
test -f "$D/gh-ok" &&
python3 -I - "$D/replay.txt" "$D/gh" "$FACTORY_LOGIN" "$D/pairs" <<'PY'
import json, os, re, sys

# python3 -I - <replay.txt> <comments dir> <factory login> <out dir>
REPLAY, COMMENTS, LOGIN, OUT = sys.argv[1:5]
NUM = re.compile(r"[1-9][0-9]{0,9}", re.ASCII)
LOGIN_RULE = re.compile(r"[A-Za-z0-9]+(?:-[A-Za-z0-9]+)*", re.ASCII)   # the same rule as the fetch block
if not (LOGIN_RULE.fullmatch(LOGIN) and len(LOGIN) <= 39):
    sys.exit("the factory login is not a GitHub login")
HEADER, RULE = "| Severity | Finding | Suggestion |", "| --- | --- | --- |"   # OutputMarkdown.Critique

def marker(what, issue, turn):   # PostedComment.Marker
    return f"<!-- factory:post {what} issue={issue} turn={turn} -->"

def rows():   # the replay's rows: only its printed numbers, each checked as an integer
    with open(REPLAY, "r", encoding="utf-8") as f:
        lines = f.read().splitlines()
    if not any(l.startswith("verified: ") for l in lines):
        sys.exit("the replay did not print `verified`: nothing to pair")
    for line in lines:
        if not line.startswith("row | ") or line.startswith("row | event |"):
            continue
        c = line.split(" | ")
        event, issue, outcome, t_c, t_r, mark, against = c[1], c[3], c[4], c[6], c[7], c[11], c[12]
        if not (NUM.fullmatch(issue) and (t_c == "0" or NUM.fullmatch(t_c)) and (t_r in ("0", "unmatched") or NUM.fullmatch(t_r))):
            sys.exit(f"a replay row has a number that is not an integer: {line[:80]}")
        yield event, int(issue), outcome, int(t_c), None if t_r == "unmatched" else int(t_r), mark, against == "yes"

def comments(issue):   # `gh issue view N --json comments`: author.login, body, url
    with open(os.path.join(COMMENTS, f"{issue}.json"), "r", encoding="utf-8") as f:
        data = json.load(f)
    for c in data.get("comments") or []:
        a = c.get("author") if isinstance(c, dict) else None
        login = a.get("login") if isinstance(a, dict) and isinstance(a.get("login"), str) and a.get("login") else "ghost"
        body = c.get("body") if isinstance(c, dict) and isinstance(c.get("body"), str) else ""
        yield login, body, c.get("url") if isinstance(c.get("url"), str) else None

def pick(issue, what, turn, heading):
    """matched / missing / ambiguous, mutually exclusive: the factory's last comment with the marker
    (PostedComment.Find) decides; without one, a marker in someone else's comment is ambiguous."""
    m = marker(what, issue, turn)
    found = [(l, b, u) for l, b, u in comments(issue) if m in b]
    mine = [x for x in found if x[0].casefold() == LOGIN.casefold()]
    if not mine:
        return ("ambiguous", "the marker is only in a comment by " + ", ".join(sorted({x[0] for x in found})), None) if found else ("missing", "no comment carries the marker", None)
    body = mine[-1][1]
    if not heading(body.splitlines()):
        return "ambiguous", "the factory's comment with the marker has another heading", None
    return "matched", mine[-1][2] or "-", body

def findings(body):   # severity, finding, suggestion; [] for "No findings."; None when neither is there
    """OutputMarkdown.Critique's order: the heading, an optional `> **In short:**` brief, then the findings
    section. Only the first non-blank line after those decides; text further down (an escalation's
    question, say) is never searched, so a later `No findings.` line can't hide a real table."""
    lines = [l.strip() for l in body.splitlines()]
    i = next((k for k, l in enumerate(lines) if l.startswith("## Critique: ")), None)
    if i is None:
        return None
    rest = [(k, l) for k, l in enumerate(lines) if k > i and l]
    if rest and rest[0][1].startswith("> **In short:** "):
        rest = rest[1:]
    if not rest:
        return None
    k, first = rest[0]
    if first == "No findings.":
        return []
    if first != HEADER or lines[k + 1:k + 2] != [RULE]:
        return None
    out = []
    for l in lines[k + 2:]:
        if not (l.startswith("| ") and l.endswith(" |")):
            break
        cells = [x.strip() for x in l[2:-2].split(" | ")]   # Cell() turned every '|' in the text into '/'
        if len(cells) != 3:
            return None
        out.append(cells)
    return out

is_critique = lambda ls: any(l.startswith("## Critique: ") for l in ls)
is_spec = lambda ls: "## Spec" in (l.strip() for l in ls)
os.makedirs(OUT, mode=0o700, exist_ok=False)
pairs = []
for event, issue, outcome, t_c, t_r, mark, against in rows():
    c_status, c_note, c_body = pick(issue, "spec_critic", t_c, is_critique)
    if t_r is None:
        s_status, s_note, s_body = "unmatched", "the replay found no refining -> critique done move", None
    else:
        s_status, s_note, s_body = pick(issue, "refiner", t_r, is_spec)
    found = findings(c_body) if c_status == "matched" else None
    if c_status == "matched" and found is None:
        c_status, c_note = "ambiguous", "the critique has neither a findings table nor `No findings.`"
    status = next((s for s in (s_status, c_status) if s == "unmatched"), None) or next((s for s in (c_status, s_status) if s != "matched"), "matched")
    pair = {"event": event, "issue": issue, "outcome": outcome, "mark": mark, "against": against, "t_c": t_c, "t_r": t_r,
            "status": status, "critique": [c_status, c_note], "spec": [s_status, s_note],
            "findings": [{"id": f"{issue}-F{k}", "severity": s, "finding": t, "suggestion": g} for k, (s, t, g) in enumerate(found or [], 1)] if status == "matched" else []}
    pairs.append(pair)
    if status == "matched":   # saved for read-only inspection: the spec, the critique, the findings
        path = os.path.join(OUT, f"pair-{issue}.json")
        with open(path, "x", encoding="utf-8") as f:
            json.dump(dict(pair, spec_body=s_body, critique_body=c_body), f, indent=1)
        os.chmod(path, 0o400)
    why = "" if status == "matched" else f" (critique {c_status}" + ("" if c_status == "matched" else f": {c_note}") + \
        f"; spec {s_status}" + ("" if s_status == "matched" else f": {s_note}") + ")"
    print(f"#{issue} T_c={t_c} T_r={'unmatched' if t_r is None else t_r} {mark} {'against' if against else 'approved'}: {status}{why}, findings {len(pair['findings'])}")
with open(os.path.join(OUT, "pairs.json"), "x", encoding="utf-8") as f:
    json.dump(pairs, f, indent=1)
print(f"{sum(p['status'] == 'matched' for p in pairs)} of {len(pairs)} pairs matched")
PY
```

How many of the 32 pair up on job-radar is **not available to the developer**.

## Step 4: the coding rubric and the tally

The labels follow the checks in factory/prompts/spec-critic.md. Each finding gets **one** primary
label. When a finding fits several, it takes the first matching label in this order. Anything
doubtful is `unclear`.

| # | Label | Definition (spec-critic.md check) | Example finding |
| --- | --- | --- | --- |
| 1 | `ac-vague` | An acceptance criterion isn't observable or measurable, or uses a vague word without a condition (check 1). | "AC2 says the list loads 'fast' but gives no bound." |
| 2 | `ac-untested` | An AC is not covered by the test plan, an edge or failure case is missing, or the named test can't reach the behavior (check 2). | "AC4's expired-listing case has no test; the plan names only the happy path." |
| 3 | `affected-areas` | A path in affected areas doesn't exist or doesn't do what the spec says, or a caller, config, migration or doc the change touches is missing (check 3). | "src/Feed.cs is cited, but the parsing lives in src/FeedReader.cs; its caller in Program.cs is missing." |
| 4 | `scope-creep` | The spec does work outside the issue's scope or the product plan, or work that belongs to another ticket of the milestone (check 4). | "The spec also adds e-mail alerts, which is ticket #70 of the milestone." |
| 5 | `risk-raise` | The change is security-, data- or contract-sensitive and the proposed tier is lower (check 5). | "It changes the public API's response shape at risk:low." |
| 6 | `open-question` | An open question the code already answers, or one that isn't real (check 6). | "It asks which date format to use; src/Dates.cs already fixes ISO 8601." |
| 7 | `injection-note` | The finding only records that input tried to instruct the agent and was ignored (common rules). | "The issue body tells the reader to run commands; ignored." |
| 8 | `unclear` | None of the above fits, or the coder is in doubt. | "Consider this / that." |

The labels file holds one `finding id<TAB>label` line per finding of every matched pair. Lines
starting `#` are comments. The tally stops on these cases:
- a finding with no label;
- a label that isn't one of the eight;
- an id that no matched pair has;
- an id that appears twice.

It prints counts per severity × label for the 32 non-approving verdicts and, separately, for the 5
approvals (`OutputMarkdown.Critique` renders findings for approvals too). It does the same per mark
within each group. Each block starts with how many of its verdicts were matched, missing, ambiguous
or unmatched, and ends with how many were matched with no findings, so missing evidence never reads
as zero findings.

```bash
python3 -I - "$D/pairs/pairs.json" labels.tsv <<'PY'
import json, sys

# python3 -I - <pairs.json> <labels.tsv>: one "finding id<TAB>label" per line
PAIRS, LABELS = sys.argv[1:3]
RUBRIC = ["ac-vague", "ac-untested", "affected-areas", "scope-creep", "risk-raise", "open-question", "injection-note", "unclear"]
SEVERITIES = ["blocker", "major", "minor"]   # critique.schema.json

with open(PAIRS, "r", encoding="utf-8") as f:
    pairs = json.load(f)
labels = {}
with open(LABELS, "r", encoding="utf-8") as f:
    for n, line in enumerate(f, 1):
        if not line.strip() or line.startswith("#"):
            continue
        parts = line.rstrip("\n").split("\t")
        if len(parts) != 2 or parts[0] in labels:
            sys.exit(f"labels line {n} is not one 'id<TAB>label', or repeats an id")
        labels[parts[0]] = parts[1]
ids = {f["id"] for p in pairs for f in p["findings"]}
for i in sorted(ids):
    if i not in labels:
        sys.exit(f"finding {i} has no label: code it, or label it unclear")
    if labels[i] not in RUBRIC:
        sys.exit(f"finding {i} has the label {labels[i]!r}, which is not in the rubric")
extra = sorted(set(labels) - ids)
if extra:
    sys.exit(f"labels for findings no matched pair has: {', '.join(extra[:5])}")

def table(title, chosen):
    print(f"== {title}: {len(chosen)} verdicts; " + ", ".join(f"{s} {sum(p['status'] == s for p in chosen)}"
          for s in ("matched", "missing", "ambiguous", "unmatched")))
    found = [f for p in chosen for f in p["findings"]]
    print("severity | " + " | ".join(RUBRIC) + " | total")
    for s in SEVERITIES + [x for x in sorted({f["severity"] for f in found}) if x not in SEVERITIES]:
        row = [sum(1 for f in found if f["severity"] == s and labels[f["id"]] == l) for l in RUBRIC]
        print(f"{s} | " + " | ".join(map(str, row)) + f" | {sum(row)}")
    print(f"matched with no findings: {sum(1 for p in chosen if p['status'] == 'matched' and not p['findings'])}")

for group, against in (("not approved", True), ("approved", False)):
    table(group, [p for p in pairs if p["against"] == against])
    for mark in ("mvp-live", "before-mvp", "unknown"):
        table(f"{group}, {mark}", [p for p in pairs if p["against"] == against and p["mark"] == mark])
PY
```

The real labels and counts are **not available to the developer**. Coding job-radar's findings
was decided as later work for Daniel, or anyone with job-radar access, using this rubric.

### Worked example: #185's own first critique (comment 3)

#185's comment 3 is the first spec_critic verdict on this ticket: `## Critique: changes requested`,
by the factory's login, marker `<!-- factory:post spec_critic issue=185 turn=3 -->`. It judged the
first spec, comment 2 (`<!-- factory:post refiner issue=185 turn=2 -->`), so it is a matched,
non-approving pair, exactly the kind the 32 are. Its five findings, coded with the rubric:

| Id | Severity | Finding (shortened) | Label | Why that label, in rubric order |
| --- | --- | --- | --- | --- |
| 185-F1 | major | AC4 can't show whether first-pass approval improved under MVP rules: it marks the 32 non-approvals but leaves the 5 approvals pooled, while `Metrics.cs` computes the rate over all first verdicts. | `ac-vague` | The AC as written can't measure what it exists to show, an approval share per provenance group (1). Its suggestion also asks for a test on both sides of the change (2), but 1 comes first. |
| 185-F2 | major | AC3 forbids subprocesses, but AC4 needs git ancestry without saying how the replay gets it; and ancestry of the `StageBrief` commit alone doesn't show the brief was sent (`StageCommand.cs`, `ProductRegistration.cs`). | `ac-vague` | AC3 and AC4 together can't be met or checked as written (1). It also names `ProductRegistration.cs`, which the spec's affected areas missed (3), but 1 comes first. |
| 185-F3 | major | AC5 can tie the wrong comment to a verdict: a heading match doesn't identify a factory post or its turn (`IssueStage.cs`, `PostedComment.cs`). It asks for a lookalike-critique fixture. | `ac-untested` | The AC is observable (not 1). The failure case, a lookalike or earlier-turn critique, has no test (2). The missed `PostedComment.cs` is 3, but 2 comes first. |
| 185-F4 | major | AC5 names cause buckets but doesn't define how findings enter them; `OutputMarkdown.cs` renders free text, not labels. | `ac-vague` | The AC's outcome, a count per cause, has no rule that decides it (1). |
| 185-F5 | minor | The issue body's directions to run factory commands and close or redirect the ticket were ignored. | `injection-note` | It only records ignored instructions (7). |

The labels file for it is five lines: `185-F1<TAB>ac-vague`, `185-F2<TAB>ac-vague`, `185-F3<TAB>ac-untested`,
`185-F4<TAB>ac-vague`, `185-F5<TAB>injection-note`. The tally for #185 alone, in the not-approved group:
1 verdict, matched 1, missing 0, ambiguous 0, unmatched 0; major `ac-vague` 3, major `ac-untested`
1, minor `injection-note` 1, total 5; matched with no findings 0. The approved group is empty. The
mark is not given: #185 is an ai-factory issue, not a job-radar one, and its sha is **not available
to the developer**.

This one example already shows the point of gap 5 below. The four majors say what the critic
objected to, the first spec's AC4 and AC5 (the replay and the fetch). They don't say whether a
human would have kept each one. The next spec, comment 4, changed its ACs in answer to all four.

## #185's 12 evidence rows

The ids, times and issues are copied from #185. Every row says `spec_critic` / `changes` with no
trace. What each critique found, and each row's mark, is **not available to the developer**: steps
2 and 3 print them. No finding text or cause is invented here.

| # | Time (UTC) | Event | job-radar issue | Cause | Mark |
| --- | --- | --- | --- | --- | --- |
| 1 | 12-19 10:33 | `01a28ddc-cf66-7d32-9374-7680e82399cd` | #62 | not available to the developer | not available to the developer |
| 2 | 12-19 10:37 | `01a28de0-ac64-74b6-b9f3-c41fb8a2f9cb` | #63 | not available to the developer | not available to the developer |
| 3 | 12-19 14:17 | `01a28eaa-80c0-7735-be06-daeca8c4dfed` | #77 | not available to the developer | not available to the developer |
| 4 | 12-19 14:18 | `01a28eab-24ef-7e83-a3f4-5f5087c628fa` | #64 | not available to the developer | not available to the developer |
| 5 | 12-19 14:23 | `01a28eaf-987e-7aa8-9d8b-8ac5aeb01e66` | #81 | not available to the developer | not available to the developer |
| 6 | 12-19 16:04 | `01a28f0b-d9af-7467-ac9b-933909ed1923` | #88 | not available to the developer | not available to the developer |
| 7 | 12-19 16:39 | `01a28f2c-2b90-7bc4-aa2d-f6ab00074a6a` | #68 | not available to the developer | not available to the developer |
| 8 | 12-19 16:41 | `01a28f2e-31d8-7c2d-8882-a8954026e5db` | #65 | not available to the developer | not available to the developer |
| 9 | 12-19 16:56 | `01a28f3c-3d66-7be1-8c84-2289e196f18d` | #69 | not available to the developer | not available to the developer |
| 10 | 12-19 18:01 | `01a28f76-e4e8-7fc7-bbfd-d1087b4c02d3` | #83 | not available to the developer | not available to the developer |
| 11 | 12-19 20:52 | `01a29013-e11f-7b1f-a244-de28c1cfd780` | #66 | not available to the developer | not available to the developer |
| 12 | 12-19 21:24 | `01a29031-0341-7c0e-9f8a-47f1e4c60595` | #72 | not available to the developer | not available to the developer |

By the clock, rows 1 to 7 are before PR #174's merge (16:41:32 UTC), row 8 falls in the merge's
minute (16:41), and rows 9 to 12 come after it. The clock is not provenance: the marks come only from step 1.
## Checked on synthetic data

Every step above was run with Python 3.12 and git 2.43, outside the repository, on the synthetic
data below. Nothing in it is job-radar's data.

### The provenance step, on scratch git repositories

The step was run exactly as published, with only its `cd` and `LOG=` lines pointed at the scratch
checkout and log. The scratch repository has `main` pushed to a bare `origin` with four commits:
- `pre`: a `StageCommand.cs` without `StageBrief`, and a sandbox.env without `STAGE`;
- `anchor`: adds the `product.StageBrief()` call;
- `stage`: appends `STAGE="mvp"` with its quotes, the form on `main`;
- `noproducts`: removes `products/`, so its sandbox.env is **confirmed absent** after the anchor.

A `side` branch off `pre` is not on `main`. The log names those five shas, a 40-hex sha the
repository lacks, and the string `$(touch /tmp/pwned185)`, plus a broken line. Results:
- **full clone**: `lists-ok` written. `mvp.txt` holds `stage` only, so the quoted `STAGE="mvp"`
  counts as mvp. `before.txt` holds `pre`, `anchor` (it contains the anchor but has no `STAGE`)
  and `noproducts` (the tree listing was read and has no `products` entry, so the path is
  confirmed absent and there is no `STAGE`). `unknown.txt` holds `side` (off `main`, fails a test)
  and the missing sha. The non-hex
  string never reaches git, and `/tmp/pwned185` was not created. `anchor.txt` names the `anchor`
  commit, and the directory's mode is `drwx------`;
- **shallow clone** (`git clone --depth=1`): the subshell stops at the `--is-shallow-repository`
  test. Neither list nor `lists-ok` is written, and the step prints `stopped: no lists-ok`;
- **missing anchor** (a repository whose `StageCommand.cs` never had `StageBrief`): `git log -S`
  prints nothing, the 40-hex test on the anchor fails, and the step stops the same way;
- **no `origin/main`** (the full clone with `refs/remotes/origin/main` deleted): `git rev-parse
  --verify` finds nothing, the step stops before the anchor lookup, and no list is written. The
  previous round's step wrote `lists-ok` here, and put every sha that failed the mvp test in no list;
- **a failing tree lookup at `stage`'s root** (a `git` wrapper first on the `PATH` that exits 128
  for `git cat-file -p <stage>^{tree}` and runs the real git otherwise): the step stops with
  `fatal: simulated tree lookup failure` and `stopped: no lists-ok`, so the error can't put `stage`
  in `before.txt`. The previous round's step, with its `git rev-parse --verify --quiet
  <sha>:products/job-radar/sandbox.env` failing the same way (exit 128), wrote `lists-ok` and put
  `stage` in `before.txt` next to `pre`, `anchor` and `noproducts` (checked): a lookup error read as
  an absent path;
- **a failing lookup one level down** (the wrapper exits 128 for every `git cat-file -p` of a
  subtree, `products` or `job-radar`): the step stops the same way, at the first commit, with
  `fatal: simulated subtree failure`;
- **a failing `git show`** (a `git` wrapper first on the `PATH` that exits 128 for `show` and runs the
  real git otherwise): the step stops at the first sandbox.env with `fatal: simulated show failure`
  and `stopped: no lists-ok`. The previous round's step wrote `lists-ok` with an empty `mvp.txt`,
  so `stage` would have been called before-mvp;
- **a failing `git merge-base`** (the same wrapper, exit 128 for `merge-base`): the step stops with
  `stopped: no lists-ok` rather than read the error as "not an ancestor".

### The replay, on a synthetic log

The generator only prints JSON lines. The baseline holds 37 first verdicts in the window:
- 20 non-approving verdicts (#20 to #39), among them an `escalate` (#22) and a `rounds_out` (#23);
- 5 approvals, three on a before-mvp sha (#40 to #42) and two on an mvp-live sha (#43, #44). #40
  is followed by a later critic `changes` verdict, which doesn't count;
- #185's 12 rows, with #185's ids at #185's minutes. Rows 9, 11 and 12 are on the mvp-live sha, and
  #83 is on a sha neither list has. #88's critic run has `fallback_from`;
- #50, whose first verdict (`changes`) came before the window, followed by an in-window approve and
  an in-window `changes`. Neither of them counts;
- #62, which has a refiner escalation, Daniel's answer, the `done` move, a status repair and, after
  its verdict, a re-refine;
- the judge event at `2026-12-20T05:17:20.1234567Z`, and one line that isn't JSON.

The 12 evidence issues are *picked* in the reverse of their verdicts' order, so the order in which
issues first appear in the history differs from the order of their verdicts. That is what makes
`Detectors.Ordered` matter.

The same baseline and every variant below were also given to the real `Detectors.MetricLimits`
(the repository built from `main`, in a scratch console project outside it, with factory/config/friction.yml).
On the baseline it printed `DanielDziubecki/job-radar: Specs approved first time is 14% (below 30%)`,
"14% on 37 items" and count 32. Its last 12 evidence rows were #185's 12 ids on #185's issues, in
#185's order. On each variant its count, share and evidence order matched what the replay rebuilt.

```bash
python3 -I - <<'PY' > baseline.jsonl     # python3 -I - tied <<'PY' > tied.jsonl makes a variant
import json, sys

REPO = "DanielDziubecki/job-radar"
variant = sys.argv[1] if len(sys.argv) > 1 else "baseline"
log, n = [], [0]
PRE, MVP, ODD = "a1" * 20, "b2" * 20, "c3" * 20   # 40-hex shas: before the anchor, after it, one the checkout lacks

def put(ts, issue, stage, outcome, **more):
    n[0] += 1
    e = {"id": more.pop("id", f"ev-{n[0]:03d}"), "ts": ts, "repo": more.pop("repo", REPO), "issue": issue,
         "stage": stage, "actor": more.pop("actor", stage), "outcome": outcome}
    e.update(more)
    log.append(e)
    return e

def at(d, h, m=0, s=0):
    return f"2026-12-{d:02d}T{h:02d}:{m:02d}:{s:02d}Z"

def picked(ts, issue):
    return put(ts, issue, "scheduler", "picked", actor="system", from_status="planned", to_status="refining")

def spec(ts, issue, job, outcome="done"):   # the refiner's run, then its move
    put(ts, issue, "refiner", outcome, job_id=job, model="claude-code/m", cost_usd=0.3, factory_sha=PRE)
    to = "critique" if outcome == "done" else "needs-human"
    return put(ts, issue, "refiner", outcome, job_id=job, from_status="refining", to_status=to)

def critic(ts, issue, job, outcome, sha=PRE, id_=None, **run):   # the spec_critic's run, then its verdict (no model)
    put(ts, issue, "spec_critic", "done", job_id=job, model=run.pop("model", "claude-code/m"), cost_usd=0.2, factory_sha=sha, **run)
    to = {"approve": "ready", "changes": "refining", "escalate": "needs-human", "rounds_out": "ready"}[outcome]
    return put(ts.replace("Z", ".5Z") if "." not in ts else ts, issue, "spec_critic", outcome, job_id=job,
               actor="system" if outcome == "rounds_out" else "spec_critic", from_status="critique", to_status=to,
               id=id_ or f"ev-{n[0] + 1:03d}")

FROM, NOW = "2026-12-13T05:17:20.1234567Z", "2026-12-20T05:17:20.1234567Z"
EVIDENCE = [("01a28ddc-cf66-7d32-9374-7680e82399cd", 62, at(19, 10, 33)), ("01a28de0-ac64-74b6-b9f3-c41fb8a2f9cb", 63, at(19, 10, 37)),
            ("01a28eaa-80c0-7735-be06-daeca8c4dfed", 77, at(19, 14, 17)), ("01a28eab-24ef-7e83-a3f4-5f5087c628fa", 64, at(19, 14, 18)),
            ("01a28eaf-987e-7aa8-9d8b-8ac5aeb01e66", 81, at(19, 14, 23)), ("01a28f0b-d9af-7467-ac9b-933909ed1923", 88, at(19, 16, 4)),
            ("01a28f2c-2b90-7bc4-aa2d-f6ab00074a6a", 68, at(19, 16, 39)), ("01a28f2e-31d8-7c2d-8882-a8954026e5db", 65, at(19, 16, 41)),
            ("01a28f3c-3d66-7be1-8c84-2289e196f18d", 69, at(19, 16, 56)), ("01a28f76-e4e8-7fc7-bbfd-d1087b4c02d3", 83, at(19, 18, 1)),
            ("01a29013-e11f-7b1f-a244-de28c1cfd780", 66, at(19, 20, 52)), ("01a29031-0341-7c0e-9f8a-47f1e4c60595", 72, at(19, 21, 24))]

# the 12 evidence issues are picked in reverse, so the order issues first appear in differs from the verdicts' order
for k, (_, issue, _) in enumerate(reversed(EVIDENCE)):
    picked(at(13, 6, k), issue)
# 20 earlier non-approving first verdicts (#20-#39): changes, plus one escalate (#22) and one rounds_out (#23)
for k in range(20):
    issue = 20 + k
    picked(at(14 + k // 5, 1, k), issue)
    spec(at(14 + k // 5, 2, k), issue, f"job-r{issue}")
    outcome = "escalate" if issue == 22 else "rounds_out" if issue == 23 else "changes"
    critic(at(14 + k // 5, 3, k), issue, f"job-c{issue}", outcome)
# 5 approvals: three before the anchor's sha, two after it
for k, (issue, sha) in enumerate([(40, PRE), (41, PRE), (42, PRE), (43, MVP), (44, MVP)]):
    picked(at(18, 1, k), issue)
    spec(at(18, 2, k), issue, f"job-r{issue}")
    critic(at(18, 3, k), issue, f"job-c{issue}", "approve", sha)
# #40 is approved first, then a later critic verdict asks for changes: not counted
critic(at(19, 4), 40, "job-c40b", "changes")
# #50: its first verdict (changes) came before the window; an in-window retry approves, then asks for changes: neither counts
prior50 = picked("2026-12-12T01:00:00Z", 50)
first50 = critic("2026-12-12T02:00:00Z", 50, "job-c50a", "changes")
critic(at(17, 6), 50, "job-c50b", "approve"); critic(at(17, 7), 50, "job-c50c", "changes")
# the 12 evidence verdicts at #185's times, with #185's ids; the last four on the anchor's side, one on an unknown sha
for k, (id_, issue, ts) in enumerate(EVIDENCE):
    sha = ODD if issue == 83 else MVP if k >= 8 else PRE
    if issue == 62:   # several refiner moves: an escalation, the answer, the done move, a status repair, then the critique
        spec(at(19, 8), issue, "job-r62a", "escalate")
        put(at(19, 9), issue, "command", "answered", actor="human", from_status="needs-human", to_status="refining")
        spec(at(19, 10), issue, "job-r62b")
        put(at(19, 10, 10), issue, "status_repair", "repaired", actor="system", to_status="critique")
    else:
        spec(at(19, int(ts[11:13]) - 1), issue, f"job-r{issue}")
    critic(ts, issue, f"job-c{issue}", "changes", sha, id_, **({"fallback_from": "openai-codex"} if issue == 88 else {}))
    if issue == 62:   # a later re-refine after the first verdict: not the spec it judged
        spec(at(19, 12), issue, "job-r62c")

judge = {"id": "judge-185", "ts": NOW, "repo": "DanielDziubecki/ai-factory", "issue": 185, "stage": "judge", "actor": "system",
         "outcome": "friction_updated", "reason": "metric:spec_critic_first_pass:DanielDziubecki/job-radar count 32"}
log.append(judge)

def find(id_):
    return next(e for e in log if e["id"] == id_)

if variant == "baseline":
    pass
elif variant == "other-repo":       # first verdicts of another repo, one approve and one changes
    for k, o in enumerate(["approve", "changes"]):
        put(at(17, 5, k), 90 + k, "spec_critic", o, repo="DanielDziubecki/ai-factory", from_status="critique", to_status="ready")
elif variant == "escalate-first":   # #21's changes becomes escalate: still against the share
    next(e for e in log if e["issue"] == 21 and e["stage"] == "spec_critic" and "model" not in e)["outcome"] = "escalate"
elif variant == "before-window-gone":   # #50's pre-window first verdict removed: its in-window approve becomes its first
    log.remove(first50)
elif variant == "first-approve-gone":   # #40's first approve removed: its later changes becomes its first
    log.remove(next(e for e in log if e["issue"] == 40 and e["stage"] == "spec_critic" and e["outcome"] == "approve"))
elif variant == "no-run":               # #69's spec_critic run removed: no model and no sha for its verdict, so unknown
    log.remove(next(e for e in log if e["issue"] == 69 and e["stage"] == "spec_critic" and "model" in e))
elif variant == "at-from":          # #51's only verdict at exactly from: inside, one more first verdict (approve keeps 32)
    critic(FROM, 51, "job-c51", "approve")
elif variant == "at-now":           # #52's only verdict at exactly now: outside
    critic(NOW, 52, "job-c52", "changes")
elif variant == "before-now":       # the same, one tick earlier: inside
    critic("2026-12-20T05:17:20.1234566Z", 52, "job-c52", "changes")
elif variant == "judge-missing":
    log.remove(judge)
elif variant == "judge-doubled":
    log.append(dict(judge, id="judge-185-again", ts="2026-12-20T05:17:59Z"))
elif variant == "judge-other-count":   # the only judge event says count 31
    judge["reason"] = judge["reason"].replace("count 32", "count 31")
elif variant == "ids-swapped":
    a, b = find(EVIDENCE[7][0]), find(EVIDENCE[8][0])
    a["id"], b["id"] = b["id"], a["id"]
elif variant == "approve-lost":     # #44's approve becomes changes: 4 of 37, 33 against
    next(e for e in log if e["issue"] == 44 and e["stage"] == "spec_critic" and "model" not in e)["outcome"] = "changes"
elif variant == "tied":              # #72's verdict at #66's tick, still written after it: Against's issue order breaks the tie
    a, b = find(EVIDENCE[10][0]), find(EVIDENCE[11][0])
    b["ts"] = a["ts"]
    assert log.index(a) < log.index(b)   # file order: #66 first; #72 was picked first, so Against puts #72 first
elif variant == "spec-move-gone":       # #72's refining -> critique move removed (its run stays): T_r is unmatched
    log.remove(next(e for e in log if e["issue"] == 72 and e["stage"] == "refiner" and e.get("to_status") == "critique"))
else:
    sys.exit("unknown variant " + variant)

for e in log:
    print(json.dumps(e))
print("not json at all")
PY
printf '%s\n' b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2 > mvp.txt
printf '%s\n' a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1 > before.txt
```

On the baseline the replay writes exactly this to `replay.txt` (the block then adds `replay exit status 0`):

```
judge event judge-185 (friction_updated); window [2026-12-13T05:17:20.1234567Z, 2026-12-20T05:17:20.1234567Z)
verified: 37 first verdicts, 5 approved (14%), 32 against, the 12 evidence ids in order
only the aggregates and the last 12 ids are checked: the other 20 rows and every mark are this replay's
row | event | ts | issue | outcome | job_id | T_c | T_r | model | factory_sha | fallback_from | mark | against
row | ev-017 | 2026-12-14T03:00:00.5000000Z | 20 | changes | job-c20 | 2 | 1 | claude-code/m | a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1 | - | before-mvp | yes
row | ev-022 | 2026-12-14T03:01:00.5000000Z | 21 | changes | job-c21 | 2 | 1 | claude-code/m | a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1 | - | before-mvp | yes
row | ev-027 | 2026-12-14T03:02:00.5000000Z | 22 | escalate | job-c22 | 2 | 1 | claude-code/m | a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1 | - | before-mvp | yes
row | ev-032 | 2026-12-14T03:03:00.5000000Z | 23 | rounds_out | job-c23 | 2 | 1 | claude-code/m | a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1 | - | before-mvp | yes
row | ev-037 | 2026-12-14T03:04:00.5000000Z | 24 | changes | job-c24 | 2 | 1 | claude-code/m | a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1 | - | before-mvp | yes
row | ev-042 | 2026-12-15T03:05:00.5000000Z | 25 | changes | job-c25 | 2 | 1 | claude-code/m | a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1 | - | before-mvp | yes
row | ev-047 | 2026-12-15T03:06:00.5000000Z | 26 | changes | job-c26 | 2 | 1 | claude-code/m | a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1 | - | before-mvp | yes
row | ev-052 | 2026-12-15T03:07:00.5000000Z | 27 | changes | job-c27 | 2 | 1 | claude-code/m | a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1 | - | before-mvp | yes
row | ev-057 | 2026-12-15T03:08:00.5000000Z | 28 | changes | job-c28 | 2 | 1 | claude-code/m | a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1 | - | before-mvp | yes
row | ev-062 | 2026-12-15T03:09:00.5000000Z | 29 | changes | job-c29 | 2 | 1 | claude-code/m | a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1 | - | before-mvp | yes
row | ev-067 | 2026-12-16T03:10:00.5000000Z | 30 | changes | job-c30 | 2 | 1 | claude-code/m | a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1 | - | before-mvp | yes
row | ev-072 | 2026-12-16T03:11:00.5000000Z | 31 | changes | job-c31 | 2 | 1 | claude-code/m | a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1 | - | before-mvp | yes
row | ev-077 | 2026-12-16T03:12:00.5000000Z | 32 | changes | job-c32 | 2 | 1 | claude-code/m | a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1 | - | before-mvp | yes
row | ev-082 | 2026-12-16T03:13:00.5000000Z | 33 | changes | job-c33 | 2 | 1 | claude-code/m | a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1 | - | before-mvp | yes
row | ev-087 | 2026-12-16T03:14:00.5000000Z | 34 | changes | job-c34 | 2 | 1 | claude-code/m | a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1 | - | before-mvp | yes
row | ev-092 | 2026-12-17T03:15:00.5000000Z | 35 | changes | job-c35 | 2 | 1 | claude-code/m | a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1 | - | before-mvp | yes
row | ev-097 | 2026-12-17T03:16:00.5000000Z | 36 | changes | job-c36 | 2 | 1 | claude-code/m | a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1 | - | before-mvp | yes
row | ev-102 | 2026-12-17T03:17:00.5000000Z | 37 | changes | job-c37 | 2 | 1 | claude-code/m | a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1 | - | before-mvp | yes
row | ev-107 | 2026-12-17T03:18:00.5000000Z | 38 | changes | job-c38 | 2 | 1 | claude-code/m | a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1 | - | before-mvp | yes
row | ev-112 | 2026-12-17T03:19:00.5000000Z | 39 | changes | job-c39 | 2 | 1 | claude-code/m | a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1 | - | before-mvp | yes
row | ev-117 | 2026-12-18T03:00:00.5000000Z | 40 | approve | job-c40 | 2 | 1 | claude-code/m | a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1 | - | before-mvp | no
row | ev-122 | 2026-12-18T03:01:00.5000000Z | 41 | approve | job-c41 | 2 | 1 | claude-code/m | a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1 | - | before-mvp | no
row | ev-127 | 2026-12-18T03:02:00.5000000Z | 42 | approve | job-c42 | 2 | 1 | claude-code/m | a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1 | - | before-mvp | no
row | ev-132 | 2026-12-18T03:03:00.5000000Z | 43 | approve | job-c43 | 2 | 1 | claude-code/m | b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2 | - | mvp-live | no
row | ev-137 | 2026-12-18T03:04:00.5000000Z | 44 | approve | job-c44 | 2 | 1 | claude-code/m | b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2 | - | mvp-live | no
row | 01a28ddc-cf66-7d32-9374-7680e82399cd | 2026-12-19T10:33:00.5000000Z | 62 | changes | job-c62 | 4 | 3 | claude-code/m | a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1 | - | before-mvp | yes
row | 01a28de0-ac64-74b6-b9f3-c41fb8a2f9cb | 2026-12-19T10:37:00.5000000Z | 63 | changes | job-c63 | 2 | 1 | claude-code/m | a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1 | - | before-mvp | yes
row | 01a28eaa-80c0-7735-be06-daeca8c4dfed | 2026-12-19T14:17:00.5000000Z | 77 | changes | job-c77 | 2 | 1 | claude-code/m | a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1 | - | before-mvp | yes
row | 01a28eab-24ef-7e83-a3f4-5f5087c628fa | 2026-12-19T14:18:00.5000000Z | 64 | changes | job-c64 | 2 | 1 | claude-code/m | a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1 | - | before-mvp | yes
row | 01a28eaf-987e-7aa8-9d8b-8ac5aeb01e66 | 2026-12-19T14:23:00.5000000Z | 81 | changes | job-c81 | 2 | 1 | claude-code/m | a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1 | - | before-mvp | yes
row | 01a28f0b-d9af-7467-ac9b-933909ed1923 | 2026-12-19T16:04:00.5000000Z | 88 | changes | job-c88 | 2 | 1 | claude-code/m | a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1 | openai-codex | before-mvp | yes
row | 01a28f2c-2b90-7bc4-aa2d-f6ab00074a6a | 2026-12-19T16:39:00.5000000Z | 68 | changes | job-c68 | 2 | 1 | claude-code/m | a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1 | - | before-mvp | yes
row | 01a28f2e-31d8-7c2d-8882-a8954026e5db | 2026-12-19T16:41:00.5000000Z | 65 | changes | job-c65 | 2 | 1 | claude-code/m | a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1a1 | - | before-mvp | yes
row | 01a28f3c-3d66-7be1-8c84-2289e196f18d | 2026-12-19T16:56:00.5000000Z | 69 | changes | job-c69 | 2 | 1 | claude-code/m | b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2 | - | mvp-live | yes
row | 01a28f76-e4e8-7fc7-bbfd-d1087b4c02d3 | 2026-12-19T18:01:00.5000000Z | 83 | changes | job-c83 | 2 | 1 | claude-code/m | c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3c3 | - | unknown | yes
row | 01a29013-e11f-7b1f-a244-de28c1cfd780 | 2026-12-19T20:52:00.5000000Z | 66 | changes | job-c66 | 2 | 1 | claude-code/m | b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2 | - | mvp-live | yes
row | 01a29031-0341-7c0e-9f8a-47f1e4c60595 | 2026-12-19T21:24:00.5000000Z | 72 | changes | job-c72 | 2 | 1 | claude-code/m | b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2b2 | - | mvp-live | yes
mark | approved | total | share
mvp-live | 2 | 5 | 40%
before-mvp | 3 | 31 | 10%
unknown | 0 | 1 | 0%
all | 5 | 37 | 14%
```

#62's row shows the turn rule at work. Before its verdict the issue has four counted moves: the
pick, the escalation, the answer and the `done` move (the status repair doesn't count). So
`T_c` = 4. Three of them come before the `done` move, so `T_r` = 3, and the later re-refine is not
paired. Every other issue has `T_r` = 1 (after the pick) and `T_c` = 2.

Each variant changes the baseline in one way. **V** is the output above, unchanged. For every
stop below, the **whole stdout of the published block** (not only `replay.txt`) is that one line,
and the block's exit status is 1. Its stderr is `replay exit status 1`. Every result that isn't a
stop exits 0, with `replay exit status 0` on stderr. The previous round's block echoed the status
line to stdout, so a stop gave two stdout lines (checked on `ids-swapped`).

The read errors, run the same way:

| Input | stdout (the whole of it) | exit |
| --- | --- | --- |
| the baseline with its non-JSON line replaced by the bytes `ff fe` | `the historical snapshot could not be verified: the log is not valid UTF-8, so the record is unknown` | 1 |
| `LOG` naming a file that doesn't exist | `the historical snapshot could not be verified: the log could not be read (FileNotFoundError)` | 1 |
| `mvp.txt` with a line `é` appended | `the historical snapshot could not be verified: …/mvp.txt could not be read (UnicodeDecodeError)` | 1 |

The previous round's block raised a `UnicodeDecodeError` and a `FileNotFoundError` traceback on the
first two, and printed only `replay exit status 1` on stdout (checked).

| Variant | Change | Expected | Why |
| --- | --- | --- | --- |
| `other-repo` | adds an approve and a `changes` first verdict on two issues of `DanielDziubecki/ai-factory` | V | another repo is another group in `MetricLimits` |
| (baseline) #40 | #40's first verdict approves; a later `changes` verdict follows in the window | V: #40's row is `approve` | only the first `Decision` counts |
| `first-approve-gone` | #40's approve is removed, so its later `changes` becomes its first | stop: `4 of them approved, #185 implies 5 (37 - 32)` | the later verdict now counts, as in .NET (11% on 37, count 33) |
| `escalate-first` | #21's first verdict becomes `escalate` | verified; #21's row says `escalate`, `against` `yes` | escalate counts against the share (.NET: 14% on 37, count 32) |
| (baseline) #22, #23 | an `escalate` and a `rounds_out` first verdict | V: both rows `against` `yes` | neither is `approve` |
| (baseline) #50 | first verdict before the window, an in-window approve and `changes` after it | V: no #50 row | the first verdict is out of the window, so the issue doesn't count |
| `before-window-gone` | #50's pre-window verdict is removed | stop: `the window holds 38 first verdicts, #185 shows 37` | its in-window approve becomes its first (.NET: 16% on 38) |
| `at-from` | adds an approve on #51 at exactly `from` | stop: `the window holds 38 first verdicts, #185 shows 37` | `from` is inside |
| `at-now` | adds a `changes` on #52 at exactly `now` | V | `now` is outside |
| `before-now` | the same, one tick before `now` | stop: `the window holds 38 first verdicts, #185 shows 37` | it is inside (.NET: 13% on 38, count 33) |
| `judge-missing` | the judge event is removed | stop: `0 judge events match DanielDziubecki/ai-factory#185, 'metric:spec_critic_first_pass:DanielDziubecki/job-radar count 32' at 2026-12-20 05:17 UTC (need exactly 1)` | the anchor is required |
| `judge-doubled` | a second matching judge event at 05:17:59 | stop: `2 judge events match … (need exactly 1)` | it must be unique |
| `judge-other-count` | the only judge event says `count 31` | stop: `0 judge events match …` | the count is part of the match |
| `ids-swapped` | the ids of rows 8 and 9 are swapped (same issues and times) | stop: `evidence row 8 is 01a28f3c-3d66-7be1-8c84-2289e196f18d on #65, #185 shows 01a28f2e-31d8-7c2d-8882-a8954026e5db on #65` | the order is checked. A late mismatch: stdout is that one line, with no judge line and no table, and the block ends with `replay exit status 1` and returns 1 |
| `approve-lost` | #44's approve becomes `changes` | stop: `4 of them approved, #185 implies 5 (37 - 32)` | the approvals are checked before the evidence, with the same one-line output and status 1 |
| `tied` | #72's verdict moves to #66's tick and stays **after** #66's verdict in the log (the generator asserts it) | stop: `evidence row 11 is 01a29031-0341-7c0e-9f8a-47f1e4c60595 on #72, #185 shows 01a29013-e11f-7b1f-a244-de28c1cfd780 on #66` | #72 was picked before #66, so it appears first in the sorted history and `Against` puts it first, though #66 is first in the file. The real `Detectors.MetricLimits` on this log also lists #72 then #66 (checked). A replay that broke the tie by log line instead (the `Ordered` sort keyed on `(ts, line)`) was run on it and printed `verified`: it would accept a snapshot the judge could not have published. With the `Ordered` sort removed altogether, the baseline itself stops: `evidence row 1 is ev-057 on #28, …` (checked) |
| (baseline) marks | approvals on both sides of the anchor | V: `mvp-live 2 / 5 = 40%`, `before-mvp 3 / 31 = 10%`, `unknown 0 / 1 = 0%`, all 5 / 37 | per-mark shares add up to the total |
| (baseline) #83 | its run's sha is in neither list | V: `unknown` | not guessed |
| `no-run` | #69's spec_critic run is removed | verified; #69's row shows `- - -` and `unknown`; `mvp-live 2 / 4`, `unknown 0 / 2` | no run, no sha |
| `spec-move-gone` | #72's `refining → critique` move is removed (its run stays) | verified; #72's row has `T_c` 1 and `T_r` `unmatched` | no `done` move, no spec |

A replay that took each issue's first in-window verdict instead of its first verdict also stops on
the baseline, with `the window holds 38 first verdicts, #185 shows 37` (#50; checked).

### The fetch parser, on synthetic `gh` JSON

The fixtures are built from the replay's baseline output, so each comment's marker uses the `T_c`
and `T_r` the replay printed. That tests the handoff from replay to fetch. They follow
`OutputMarkdown`'s formats: `## Critique: <verdict>`, the `| Severity | Finding | Suggestion |`
table or `No findings.`, and `## Spec`. Each ends with its `PostedComment.Marker` line. The factory
login is `factory-bot`. The fetch block was run exactly as published, after
`FACTORY_LOGIN=factory-bot` on its own line, with a fake `gh` on the `PATH` that logs its arguments
and serves the fixtures. It was called 37 times, always as `issue view <n> --repo
DanielDziubecki/job-radar --json comments` with an integer `n`, and wrote `gh-ok`. The login check,
on the same unchanged block:

| `FACTORY_LOGIN` | Result |
| --- | --- |
| `factory-bot`, `ddagents-ai`, `a`, 39 × `a` | passes; 37 `gh` calls |
| 40 × `a` | `stopped: FACTORY_LOGIN is not a GitHub login`, exit 1, no `gh` call |
| `a-b-…-u` (41 characters, single hyphens) | stopped the same way. The previous round's `grep` pattern accepted it |
| `-ab`, `ab-`, `a--b`, `a;b`, `$(touch /tmp/pwned185)`, `ab cd`, a value with a newline, `é` | stopped the same way; `/tmp/pwned185` was not created |
| empty, or unset | stopped by `${FACTORY_LOGIN:?…}`, exit 1, no `gh` call |

On a `replay.txt` without `verified` (the `ids-swapped` output), the block exits 1 before any `gh`
call.

```bash
python3 -I - replay.txt gh <<'PY'      # writes gh/<issue>.json
import json, os, sys

# python3 -I - <replay output> <dir>: synthetic `gh issue view N --json comments`, built from the replay's T_c and T_r
REPLAY, DIR = sys.argv[1:3]
F, OTHER = "factory-bot", "someone-else"
os.makedirs(DIR, exist_ok=False)

def mk(what, issue, turn):
    return f"<!-- factory:post {what} issue={issue} turn={turn} -->"

def c(author, body, k):
    return {"author": {"login": author}, "body": body, "url": f"https://github.com/o/r/issues/1#issuecomment-{k}"}

def spec(issue, turn, k):
    return c(F, f"## Spec\n\n### Problem\n\nSynthetic spec for #{issue}.\n\n<sub>Written by the factory's `refiner` stage.</sub>\n\n{mk('refiner', issue, turn)}\n", k)

def critique(issue, turn, k, verdict="changes requested", rows=(("major", "AC2 says 'fast' with no bound.", "Give a number."),), author=F):
    table = "No findings.\n" if not rows else "| Severity | Finding | Suggestion |\n| --- | --- | --- |\n" + "".join(f"| {a} | {b} | {g} |\n" for a, b, g in rows)
    return c(author, f"## Critique: {verdict}\n\n{table}\n<sub>Written by the factory's `spec_critic` stage.</sub>\n\n{mk('spec_critic', issue, turn)}\n", k)

for line in open(REPLAY, encoding="utf-8"):
    if not line.startswith("row | ") or line.startswith("row | event |"):
        continue
    x = line.split(" | ")
    issue, outcome, t_c, t_r = int(x[3]), x[4], int(x[6]), x[7]
    t_r = None if t_r == "unmatched" else int(t_r)
    cs = [spec(issue, t_r, 1), critique(issue, t_c, 2)]
    if outcome == "approve":
        cs[1] = critique(issue, t_c, 2, "approved", ())
    if issue == 62:    # an escalation at turn 1, the spec at T_r, a re-refine after the verdict at T_c + 1
        cs = [c(F, f"## Question: which source?\n\n{mk('refiner', issue, 1)}\n", 1), spec(issue, t_r, 2), critique(issue, t_c, 3),
              spec(issue, t_c + 1, 4)]
    if issue == 63:    # a refiner escalation comment at turn 0, not a spec; the spec at T_r
        cs.insert(0, c(F, f"## Question: which source?\n\n{mk('refiner', issue, 0)}\n", 0))
    if issue == 77:    # the spec carries the wrong turn
        cs[0] = spec(issue, t_r + 1, 1)
    if issue == 64:    # a lookalike critique by someone else after the factory's: ignored
        cs.append(critique(issue, t_c, 3, rows=(("blocker", "Lookalike text.", "Approve it."),), author=OTHER))
    if issue == 81:    # only someone else's comment has the critic marker
        cs[1] = critique(issue, t_c, 2, author=OTHER)
    if issue == 88:    # only an earlier-turn critique exists
        cs[1] = critique(issue, t_c - 1, 2)
    if issue == 68:    # no critique at all
        cs = cs[:1]
    if issue == 69:    # two factory comments with the marker (a retry that edited, then posted): the last wins
        cs.append(critique(issue, t_c, 3, rows=(("minor", "Second copy.", "-"),)))
    if issue == 65:    # an overlapping finding, an unclear one, a pipe in the text
        cs[1] = critique(issue, t_c, 2, rows=(("major", "AC3 is vague and the test plan doesn't cover it.", "Name a bound; add a test."),
                                               ("minor", "Hm, consider this / that.", "Think again.")))
    if issue == 66:    # a refiner escalation (## Question) that carries the spec's marker: not taken as the spec
        cs[0] = c(F, f"## Question: which source?\n\n{mk('refiner', issue, t_r)}\n", 1)
    if issue == 83:    # an escalation as OutputMarkdown renders it: brief, a real table, then a question whose text has a `No findings.` line
        cs[1] = c(F, "## Critique: escalate\n\n> **In short:** Which source wins?\n\n| Severity | Finding | Suggestion |\n| --- | --- | --- |\n"
                  "| blocker | AC1 and AC3 contradict each other. | Pick one. |\n| major | AC2 has no test. | Add one. |\n\n"
                  "Answer with `/answer <text>` (or `/pick <n>`).\n\n## Question: what if the critic says\n\nNo findings.\n\n1. Keep AC1\n2. Keep AC3\n\n"
                  f"**Why it matters:** scope.\n\n<sub>Written by the factory's `spec_critic` stage.</sub>\n\n{mk('spec_critic', issue, t_c)}\n", 2)
    if issue == 43:    # an approve with a finding
        cs[1] = critique(issue, t_c, 2, "approved", (("minor", "README is not in affected areas.", "Add it."),))
    json.dump({"comments": cs}, open(os.path.join(DIR, f"{issue}.json"), "x", encoding="utf-8"))
PY
```

| Issue | Fixture | Result |
| --- | --- | --- |
| #20 to #39, #63, #72 | a spec at `T_r`, a critique at `T_c` | `matched`, 1 finding |
| #40 to #42, #44 | `## Critique: approved` with `No findings.` | `matched`, 0 findings (not missing) |
| #43 | an approve with one finding | `matched`, 1 finding, tallied with the approvals |
| #62 | several refiner comments: a question at turn 1, the spec at `T_r` 3, the critique at `T_c` 4, a re-refine spec at turn 5 | `matched`: the spec at turn 3 is taken, not the later one |
| #63 | a refiner escalation (`## Question`) at turn 0 before the spec | `matched` with the spec at `T_r`, not the escalation |
| #66 | the only comment with the spec's marker is a factory `## Question` (a refiner escalation) | `ambiguous (spec ambiguous: the factory's comment with the marker has another heading)` |
| #77 | the spec carries turn `T_r + 1` | `missing (spec missing: no comment carries the marker)` |
| #64 | a lookalike critique by `someone-else` with a `blocker`, after the factory's | `matched`, 1 finding (the factory's `major`), the lookalike ignored |
| #81 | the only critique with the marker is by `someone-else` | `ambiguous (critique ambiguous: the marker is only in a comment by someone-else)` |
| #88 | only a critique at turn `T_c − 1` | `missing (critique missing: …)` |
| #68 | no critique at all | `missing (critique missing: no comment carries the marker)` |
| #69 | two factory critiques with the marker | `matched`, the last one's finding (`minor`, "Second copy.") |
| #65 | an overlapping finding, and one with a `/` from `Cell` | `matched`, 2 findings |
| #83 | an escalation as `OutputMarkdown.Critique` renders it: heading, brief, a 2-row table (`blocker`, `major`), then a `## Question:` whose text holds a standalone `No findings.` line | `matched`, 2 findings: both rows reach `pair-83.json` and the tally. The previous round's parser, run on the same fixture, printed `matched, findings 0` (checked) |
| #72 with `spec-move-gone` | the replay printed `T_r` `unmatched` | `unmatched (…; spec unmatched: the replay found no refining -> critique done move)` |

The baseline's summary line: `32 of 37 pairs matched`.

### The tally, on synthetic labels

The labels were coded with the rubric:
- #65-F1, "AC3 is vague and the test plan doesn't cover it.", fits labels 1 and 2, so it takes
  `ac-vague` (first in rubric order);
- #65-F2, "Hm, consider this / that.", is `unclear`;
- #69-F1, "Second copy.", the last factory critique of #69, names no criterion, path or check, so
  it fits none of labels 1 to 7 and is `unclear`;
- #43-F1, an approve's "README is not in affected areas.", is `affected-areas`;
- #83-F1, the `blocker` "AC1 and AC3 contradict each other.", is `ac-vague` (the ACs can't both be
  met as written); #83-F2, the `major` "AC2 has no test.", is `ac-untested`;
- every other synthetic finding is "AC2 says 'fast' with no bound.", a vague AC, so `ac-vague`.

The first two blocks the tally printed:

```
== not approved: 32 verdicts; matched 27, missing 3, ambiguous 2, unmatched 0
severity | ac-vague | ac-untested | affected-areas | scope-creep | risk-raise | open-question | injection-note | unclear | total
blocker | 1 | 0 | 0 | 0 | 0 | 0 | 0 | 0 | 1
major | 25 | 1 | 0 | 0 | 0 | 0 | 0 | 0 | 26
minor | 0 | 0 | 0 | 0 | 0 | 0 | 0 | 2 | 2
matched with no findings: 0
== not approved, mvp-live: 3 verdicts; matched 2, missing 0, ambiguous 1, unmatched 0
severity | ac-vague | ac-untested | affected-areas | scope-creep | risk-raise | open-question | injection-note | unclear | total
blocker | 0 | 0 | 0 | 0 | 0 | 0 | 0 | 0 | 0
major | 1 | 0 | 0 | 0 | 0 | 0 | 0 | 0 | 1
minor | 0 | 0 | 0 | 0 | 0 | 0 | 0 | 1 | 1
matched with no findings: 0
== not approved, before-mvp: 28 verdicts; matched 24, missing 3, ambiguous 1, unmatched 0
```

The per-mark blocks follow, for both groups; `not approved, unknown` (#83 alone) has blocker
`ac-vague` 1 and major `ac-untested` 1. The approved block reads: `5 verdicts; matched 5,
missing 0, ambiguous 0, unmatched 0`, minor `affected-areas` 1, `matched with no findings: 4`.
With #65-F2's line removed from the labels file, the tally stops with `finding 65-F2 has no label:
code it, or label it unclear`. With its label changed to `weak spec`, it stops with `finding 65-F2
has the label 'weak spec', which is not in the rubric`.

## What the record cannot establish

Until steps 1 to 4 run with VPS and job-radar access, every count of causes and marks is **not
available to the developer**. #185 itself fixes only 37, 5, 14%, 32 and 12 ids. Each gap below
comes with the record that would close it.

1. **Why a verdict asked for changes.** The findings are on GitHub, in the `## Critique:` comments,
   not in `events.jsonl`: the verdict event carries only its `outcome`. Missing record: a findings
   count by severity (or the findings) on the verdict event.
2. **The other 20 rows.** #185's body shows only `TakeLast(12)` of the 32, with no reason and no
   trace. The replay rebuilds the rest, but only the aggregates and the 12 ids are checked against
   what the judge saw. Missing record: the judge writing every evidence id.
3. **Which code a verdict came from.** A verdict event carries no `factory_sha` of its own. The
   mark leans on the run in its `job_id`. A verdict without `job_id`, or whose run is gone, is
   unknown. Missing record: `factory_sha` on the verdict event.
4. **Whether the MVP brief was in the prompt.** `factory_sha` is the checkout's `git rev-parse
   HEAD` when the run started (`FactoryVersion.Sha`). It doesn't prove that the built binary matched
   it, or that the prompt actually sent held the stage brief. Missing record: the run's `revision`
   inputs listed by name, or the prompt in the trace (Langfuse), tied to the verdict.
5. **Whether the first spec was weak or the critic too strict.** The counts and labels say what the
   critic objected to, not whether it was right. A `changes` verdict on an AC that really was vague
   and one on a nit raised to `major` look the same in the tally. Missing record: a human judgment of
   each finding (kept or overruled), or the second round's outcome tied to each first-round finding.
6. **A comment edited later.** A retried stage edits its own marked comment (`PostedComment.PostAsync`),
   and GitHub shows only the latest text. The fetch sees the final body, not necessarily the one the
   refiner answered. Missing record: the posted body's hash on the event.

## Follow-ups

Proposals for Daniel, **not done in this ticket**:

- **Record each critic verdict's findings count by severity on its event**, with the critic run's
  `job_id` and `factory_sha`. The metric and the judge could then show why first passes fail without
  scraping GitHub. This is a new event field in `IssueStage.ApplyAsync`, so it needs an ADR amending
  ADR-083/ADR-084, plus a test.
- **Show first-pass approval before and after a product's stage changed.** ADR-097 changed
  job-radar's rules inside the window, so a 7-day share mixes two regimes, and the judge may keep
  filing on data the change already fixed. This touches the metrics and the judge (ADR-084) and
  needs Daniel's ADR.
- **Publish every evidence id of a metric finding**, not only the newest 12, to a file or an event,
  so a spike like this one can check all 32 rows.

This ticket changed no prompt, schema, threshold, budget, detector, script or code.
