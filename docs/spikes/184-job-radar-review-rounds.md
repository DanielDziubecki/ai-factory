# Spike #184: why job-radar's reviewer takes 3 rounds per issue

The judge filed `metric:loop_rounds:reviewer:DanielDziubecki/job-radar` (#184): over the 7 days up
to 2026-12-20 05:17 UTC, the reviewer gave a median of 3 verdicts per issue (p90 4) on the 37
job-radar issues it judged, and friction.yml `detectors.metrics.loop_rounds_at_least` is 3. The
finding's Count is 79. From that number alone Daniel can't tell whether the developer misses
acceptance criteria, whether the reviewer asks for what it can't see, whether non-blocking MVP
feedback still costs rounds after ADR-097, or whether some "rounds" had no model behind them at
all. This document says how the numbers are computed, which writers on `main` log an event that
counts as a reviewer round, how #184's 12 quoted events classify, and gives a read-only command that
replays the window and splits each issue's rounds by source and by code version.

It is read from the code on `main`. The developer who wrote it could not read the VPS's
`events.jsonl`, Langfuse or job-radar's PRs, so every value only the VPS holds is written **not
available to the developer**, next to the read-only command that prints it. No number here is
estimated.

This spike changed no threshold, budget, prompt, schema, merge gate, transition rule, script or
code. The only file it adds is this one: `factory/**` (friction.yml, budgets.yml, transitions.yml,
prompts, schemas), `src/**`, `scripts/**`, `tests/**`, `.github/**` and `products/**` are untouched.
Follow-ups are proposals for Daniel at the end.

## How #184's numbers are computed

**The window.** `factory judge` (`src/Factory.Cli/JudgeCommand.cs`) takes `now` once and calls
`Detectors.Find` (`src/Factory.Core/Friction/Detectors.cs`). `Find` drops the tick's journaled
waits (`EventReader.IsWait`: `stage` `tick`, `outcome` `waits`) and every `judge` event, sets
`from = now − friction.yml window_days` (7), and passes all that is left to
`Detectors.MetricLimits`.

**Per product.** `MetricLimits` keeps events with an `issue` above 0 and a non-empty `repo`, groups
them by `repo`, orders each group by `ts`, and calls `Metrics.Window(events, [], from, now)`
(`src/Factory.Core/Ui/Metrics.cs`), whose `In()` is `t >= from && t < to`: the window is
**[from, now)**. `Window` ends with `Loops = Metrics.Loops(byIssue, In, to)`, and `MetricLimits`
passes those loops to `Detectors.LoopLimits`.

**A round.** `Metrics.Loops` works per author–critic pair (`Metrics.Pairs`: developer → reviewer).
For each issue it takes the events where `Metrics.Decision(e, "reviewer")` holds and `ts < to`.
`Decision` is: `stage` is `reviewer`, `model` is absent (null), and `outcome` is `approve`,
`changes`, `escalate` or `rounds_out` (`IssueStage.RoundsOutOutcome`). So **a round is any
reviewer event with no model and one of those four outcomes**, counted over the issue's whole
history up to the window's end, not only inside the window. An issue is *judged* when at least one
of those events is in the window. Its rounds are the count of those events.

**Median and p90.** `Metrics.Median` and `Metrics.P90` are `Metrics.Quantile(xs, 0.5 / 0.9)`, the
**nearest rank**: sort, take element `ceil(q·n)` (1-based, clamped to 1…n). The result is always a
value from the sample, so a median of 3 means at least half the judged issues had three or more
reviewer events.

**The finding.** `LoopLimits` raises `metric:loop_rounds:<critic>:<repo>` when
`MedianRounds >= loop_rounds_at_least` (3) and `Verdicts("changes", "escalate", rounds_out)` is not
empty. `Verdicts` is every reviewer event with no model and one of those outcomes whose `ts` is in
**[from, now)**, on any issue of the product. It is both the evidence and, through
`Finding.Count => Evidence.Count`, **the Count (79)**. So the Count is the window's non-approve
reviewer events: it leaves approvals out, leaves out the rounds before the window that the median
includes, and is a number of events, not of issues. It differs from the 37 issues and from the
median by construction, not by error.

**What #184 shows.** `FrictionIssues.Body` (`src/Factory.Core/Friction/FrictionIssues.cs`) prints
the newest `evidence_max` (12) of the evidence (`Detectors.ToEvidence`: id, minute, issue, stage,
outcome, trace_id) and `now` only to the minute. `FrictionIssues.Event` writes one judge event per
issue opened or updated: `stage` `judge`, `actor` `system`, `repo` `DanielDziubecki/ai-factory`,
`issue` 184, `outcome` `friction_opened` or `friction_updated`, `reason`
`metric:loop_rounds:reviewer:DanielDziubecki/job-radar count 79`, and `ts` = the judge's exact
`now`. That event is how the command below recovers the exact window, as #112 and #149 do.

## Which events count as reviewer rounds

Every event `Metrics.Decision` counts is written by one of four paths on `main`. How they link to
a run: `StageCommand` builds one `EventLog.For(job, startedBy)` per `factory stage` call (the tick
passes `--job`, `TickCommand.RunStageAsync`), and `EventLog.Append` stamps that `job_id` on every
event of the call: the injection gate's event (`stage` `injection_gate`), the run event
`StageRunner.Finish` writes (with `model`, `trace_id`, `factory_sha`), and the verdict. A verdict is
tied to its run only by repo, issue and a non-empty `job_id`. `IssueStage.ApplyAsync`'s verdict
event carries no `model` and no `trace_id`; it carries `head_sha` only when the decision has one,
which no reviewer decision sets.

| Row | Writer on `main` | Stage | Actor | Outcome | From → to | job_id | trace_id | head_sha | pr | Source | Reviewer judgement? |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| (a) | a model review's verdict: `ReviewRun.FinishAsync` → `IssueStage.Decide` → `IssueStage.ApplyAsync` | `reviewer` | `reviewer` | `changes` | in-review → in-dev | yes | no | no | no | model | yes |
| (a) | the same | `reviewer` | `reviewer` | `escalate` | in-review → needs-human | yes | no | no | no | model | yes |
| (b) | a model's last round: `IssueStage.Decide` at `loops.review_rounds` (3), no blocker (`IssueStage.HasBlocker` false) and the onward `in-review → ready-to-merge by system on rounds_out` row | `reviewer` | `system` | `rounds_out` | in-review → ready-to-merge | yes | no | no | no | model | yes (its findings go to a follow-up issue) |
| (b) | the same, with a blocker: `escalate` with `Summary = HumanBrief.RoundsOut(…)` ("The reviewer still asks for changes after round N of M (budgets.yml loops.review_rounds), so the factory stopped the loop. …") | `reviewer` | `reviewer` | `escalate` | in-review → needs-human | yes | no | no | no | model | yes |
| (c) | `ReviewRun.FinishAsync`'s approve record: when the decision has no move (a plain approval), and for an MVP (`IssueStage.Mvp`, ADR-097) after a `rounds_out` to ready-to-merge in the same job | `reviewer` | `reviewer` | `approve` | none | yes | yes (the run's) | yes | yes | model | a plain approve is one; after a `rounds_out` it **repeats** row (b)'s judgement, so that job counts **two** rounds |
| (d) | red CI: `StageCommand.SendBackForCiAsync` with `PullRequestChecks.ChangesResult()` through `IssueStage.Decide`, then `ApplyAsync` | `reviewer` | `reviewer` | `changes` | in-review → in-dev | yes | no | no | no | CI | **no**: no model ran |
| (d) | the same, at the `review_rounds` bound | `reviewer` | `system` | `rounds_out` | in-review → ready-to-merge | yes | no | no | no | CI | **no** |

Notes:
- **Row (d) has no model run, no injection gate event and no approve record.** In `StageCommand`
  the CI check (`PullRequestChecks.State(checks)` → `CiState.Failed` → `SendBackForCiAsync`, line
  ~195) comes before the injection gate (`InjectionGate.CheckAsync`, line ~227) and before any model
  runs, and `SendBackForCiAsync` never calls `ReviewRun.FinishAsync`, so no approve is written.
- **CI can't log `escalate`** with transitions.yml as it is on `main`. `ChangesResult()` is
  `{verdict: changes}` with no `findings`, so `HasBlocker` is false; and transitions.yml has
  `{from: in-review, to: ready-to-merge, by: system, on: rounds_out}`. So at the bound `Decide`
  takes the onward `rounds_out` branch, never the `escalate` one. (For a production product that
  `rounds_out` adds `attention:needs-human`; for an MVP it doesn't.)
- **Rows (a)/(d) `changes` and (b)/(d) `rounds_out` look the same in the log.** Only the job tells
  them apart: a model's verdict has a reviewer run event in its job; a CI send-back has neither a
  run nor a gate event. The command's source rule below uses that, and it is evidence, not proof.
- `IssueStage.Decide` counts the bound with `EventReader.MovesSinceHuman(repo, issue, "in-review",
  "in-dev")`: the in-review → in-dev moves since the issue last left needs-human, without the merge
  gate's `conflicts_with_main` send-backs (ADR-099). That counter is not the metric's: the metric
  counts every reviewer verdict in history, including approvals, rounds_out and escalations, and
  never restarts after Daniel answers. Both are printed below.
- The **"without likely CI" view** removes only rows (d) that the source rule labels likely CI.
  A verdict whose source is unknown stays in.

**Source rule** (what the command prints):
- `model`: the verdict's job (same repo, issue, non-empty `job_id`) holds exactly one reviewer event
  with a `model`.
- `likely CI`: a `changes` (actor reviewer, in-review → in-dev) or a `rounds_out` (actor system,
  in-review → ready-to-merge) with a non-empty `job_id`, no reviewer model event and no
  `injection_gate` event in its job.
- `unknown`: everything else: no `job_id`, several runs in the job, a gate event with no run, and
  any `approve` or `escalate` with no linked run (CI never writes those).

A reviewer event whose (actor, outcome, from, to) matches no row above is printed `unclassified`.

## The 12 events #184 quotes

From #184 alone (its evidence table and its "What the events say" excerpts). None has a trace in
#184's table, which fits: `ApplyAsync`'s verdicts carry no `trace_id`.

| Event id | Time (UTC) | Issue | Outcome | AC2 row and kind | Source |
| --- | --- | --- | --- | --- | --- |
| `01a28efc-f8df-7f2c-8ea0-5dba8618eb62` | 12-19 15:47 | job-radar#70 | rounds_out | (b) or (d): a `rounds_out`. Its summary is `IssueStage.Decide`'s held text ("The reviewer's last round (budgets.yml loops.review_rounds) found no blocker…"), which `Decide` writes only when the PR is held (`held = pr && !Mvp`): so the product was not an MVP **in the code that wrote it** | not available to the developer (a model's last round and a CI send-back at the bound both write that text) |
| `01a28f21-3079-78be-aaf9-ff83d7de0059` | 12-19 16:27 | job-radar#88 | changes | (a) or (d) | not available to the developer |
| `01a28f5f-4568-73ca-b13b-f4d53d47792e` | 12-19 17:35 | job-radar#64 | changes | (a) or (d) | not available to the developer |
| `01a28fa2-4aa8-7e6c-a66e-94d2d200da27` | 12-19 18:48 | job-radar#65 | changes | (a) or (d) | not available to the developer |
| `01a2901b-2f1d-703d-8675-7f4416725a14` | 12-19 21:00 | job-radar#67 | changes | (a) or (d) | not available to the developer |
| `01a2901b-695a-75b7-8d11-52d03a907930` | 12-19 21:00 | job-radar#71 | changes | (a) or (d) | not available to the developer |
| `01a2902f-296e-7d6d-b240-757240e0e5e4` | 12-19 21:22 | job-radar#67 | changes | (a) or (d) | not available to the developer |
| `01a29074-225d-72f1-bc77-c7d68e4d264e` | 12-19 22:37 | job-radar#71 | changes | (a) or (d) | not available to the developer |
| `01a29086-6fb4-7e1e-86fa-2c2c1bc7af90` | 12-19 22:57 | job-radar#71 | escalate | (a) or (b): its summary starts like the `HumanBrief.RoundsOut` text ("still asks for changes after round 3 of 3 (budgets.yml loops.review_rounds), so the factory stopped the loop"), which is **consistent with** row (b), a bounded escalation with a blocker, but doesn't prove it: a row (a) escalate carries `HumanBrief.Escalated`, which keeps the model's own brief, and a brief can open with the same words. Whether the last round had a blocker is not available to the developer (it is in the linked review's findings) | **model**: CI can't log `escalate` (row (d) notes); both (a) and (b) come from a model review |
| `01a290ac-279b-76f8-80ff-a506c498e8c7` | 12-19 23:38 | job-radar#66 | changes | (a) or (d) | not available to the developer |
| `01a290cd-2999-7db5-a67d-15204dbf2b95` | 12-20 00:14 | job-radar#66 | changes | (a) or (d) | not available to the developer |
| `01a290e0-f38f-7885-a18e-16f13cd60d58` | 12-20 00:36 | job-radar#66 | rounds_out | (b) or (d) | not available to the developer; #184 quotes no text for it (an MVP `rounds_out` has no summary), and whether an approve record follows it in its job is not available to the developer |

The other 67 of the 79 events, the 37 issues and their rounds are **not available to the
developer**: #184 doesn't list them. The command below prints them.

## When ADR-097 went live

ADR-097 (docs/DECISIONS.md: an MVP's judges block only on what matters, and its loops end at the
merge gate) is one commit, **`48c5dddc548bacbe6d4439cd32da1a0becd1aa56`** (2026-12-19 16:33:47
UTC, "products: an MVP stage whose judges keep a round for what matters, and whose loops end at the
merge gate (ADR-097)"). It adds `ProductRegistration.StageBrief`/`MvpBrief`, `IssueStage.Mvp`,
`ReviewRun.FinishAsync`'s MVP approve, the prompt text, and `STAGE="mvp"` in
`products/job-radar/sandbox.env` (`git log -S MvpBrief`, `-S stage.Mvp`, `-S STAGE=` all name only
it). It reached `main` with the merge of PR #174, `e222560834f93b70817e625f82289fe1a2310f5d`
(2026-12-19 16:41:32 UTC). So 10 of the 12 quoted events (16:27 onwards) are after the merge **by
the clock**, but the clock doesn't say what the VPS ran: a merge reaches the live factory only when
the VPS checkout is pulled.

**Code-provenance cohorts**, from the `factory_sha` of the verdict's job's single reviewer run
(`StageRunner`: `FactoryVersion.Sha`, the VPS checkout's HEAD):
- **after**: the sha has `48c5ddd` as an ancestor **and** `git show <sha>:products/job-radar/sandbox.env`
  has the effective stage `mvp` (on `main` or not), read as `ProductRegistration.Load` reads it:
  comment and blank lines skipped, quotes trimmed, the **last** `STAGE=` line wins, production when
  there is none;
- **before**: the sha is on `main` and fails either test (pre-ADR, or post-ADR with job-radar
  registered as production);
- **unknown**: no `job_id`, no run, several runs, no `factory_sha`, a sha the checkout lacks, or a
  sha off `main` that fails a test.

**The cohorts show the factory's code version, not whether the reviewer received `MvpBrief`.**
`StageCommand` adds `product.StageBrief()` to the inputs at run time, read from the sandbox.env the
VPS has on disk. Only the generation's recorded input in Langfuse shows that the brief was in the
prompt; `factory diagnose` (`LangfuseReader`, `HttpLangfuseReader.Parse`) reads observations' name,
level, status, model and **output**, not their input, so it can't show it. Event 01a28efc above
(15:47, the held text, before the merge by the clock) is the kind of record production-stage code
writes.

## The command that fills it in

Run on the VPS. It needs only `python3` (Ubuntu ships it), runs with `python3 -I`, imports only
the standard library, opens the log and the two sha files read-only, makes no network call and
writes nothing except the lists in a fresh private `mktemp -d` directory (mode 0700, never a fixed
name in shared `/tmp`). Everything it matches on is written into it from #184 by hand, never read
from issue text at run time: the judge event's repo, issue, reason and published minute, the
product, the four published numbers and the 12 evidence rows.

First, the two commit lists, built from the shas the log actually recorded, in the factory's
checkout after `git fetch`. The replay runs only if the lists were built: the subshell stops at the
first error, and only its last line writes the `lists-ok` marker. Each sha is taken from the log
only if it is 40 hex digits, so nothing else from the log reaches `git`. The checkout must have
full history: in a shallow clone `git merge-base --is-ancestor` can answer "no" (exit 1) because its
walk stopped at the shallow boundary, which would label an *after* run *before*, so the subshell
stops when `git rev-parse --is-shallow-repository` isn't `false` (run `git fetch --unshallow`
first), as #149's does. It also stops on a **partial clone** (`extensions.partialClone`, a
`remote.*.promisor` setting or a `.promisor` pack): there `git cat-file`/`git show` would fetch a
missing object from the promisor remote and write it into the checkout, so the block also exports
`GIT_NO_LAZY_FETCH=1` (honoured from git 2.44). It resolves `origin/main` once, before any sha is
looked at, and stops if it can't be resolved, rather than writing every sha off as unknown.

```bash
A=48c5dddc548bacbe6d4439cd32da1a0becd1aa56
LOG=~/.local/state/factory/events.jsonl
D=$(mktemp -d)
(
  set -eu
  case "$D" in /*) ;; *) exit 1 ;; esac
  test -d "$D"
  # no network: Git must never fetch a missing object on demand (a partial clone's promisor remote)
  export GIT_NO_LAZY_FETCH=1                                   # git 2.44+ refuses lazy fetches
  if [ -n "$(git config --get extensions.partialClone || true)" ] ||
     [ -n "$(git config --get-regexp '^remote\..*\.promisor$' || true)" ] ||
     ls "$(git rev-parse --git-common-dir)"/objects/pack/*.promisor >/dev/null 2>&1; then
    echo "partial clone: Git could fetch missing objects; use a full clone" >&2; exit 1
  fi
  # main resolved once: without it no sha could be called before
  M=$(git rev-parse --verify --quiet 'origin/main^{commit}') ||
    { echo "origin/main can't be resolved: git fetch origin main first" >&2; exit 1; }
  # every distinct factory_sha in the log, read-only
  python3 -I - "$LOG" > "$D/shas.txt" <<'PY'
import json, re, sys
def bad_constant(c):   # NaN, Infinity, -Infinity are not JSON
    raise ValueError(c)
seen = set()
with open(sys.argv[1], "r", encoding="utf-8", errors="replace") as f:
    for line in f:
        try:
            e = json.loads(line, parse_constant=bad_constant)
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
  # a shallow checkout can't prove that a sha lacks ADR-097: stop rather than call it before
  test "$(git rev-parse --is-shallow-repository)" = false
  git cat-file -e "$A^{commit}"
  while read -r sha; do
    [ -n "$sha" ] || continue
    git cat-file -e "$sha^{commit}" 2>/dev/null || continue     # not in this checkout: unknown
    has=no
    if git merge-base --is-ancestor "$A" "$sha"; then has=yes
    else
      rc=$?
      [ "$rc" -eq 1 ] || continue                                # git couldn't tell: unknown
    fi
    # the effective stage, as ProductRegistration.Load reads it: the last STAGE line wins, production when unset
    stage=$(git show "$sha:products/job-radar/sandbox.env" 2>/dev/null | python3 -I -c '
import sys
stage = "production"
for raw in sys.stdin:
    line = raw.strip()
    if not line or line.startswith("#"):
        continue
    key, _, value = line.partition("=")
    if key == "STAGE":
        stage = value.strip("\"")
print(stage)')
    mvp=no
    [ "$stage" = mvp ] && mvp=yes
    if [ "$has" = yes ] && [ "$mvp" = yes ]; then
      echo "$sha" >> "$D/after.txt"                              # the ADR-097 code, and job-radar registered as an MVP
    elif git merge-base --is-ancestor "$sha" "$M"; then         # on main and fails either test
      echo "$sha" >> "$D/before.txt"
    fi                                                           # off main and fails a test: unknown
  done < "$D/shas.txt"
  touch "$D/lists-ok"
)
```

Then the replay, only if the lists were built:

```bash
test -n "$D" && test -f "$D/lists-ok" &&
python3 -I - --log "$LOG" --after "$D/after.txt" --before "$D/before.txt" <<'PY'
import argparse, json, math, re, sys
from datetime import datetime

# what #184 states, written in by hand (never read from issue text)
JUDGE_REPO, JUDGE_ISSUE = "DanielDziubecki/ai-factory", 184
JUDGE_REASON = "metric:loop_rounds:reviewer:DanielDziubecki/job-radar count 79"
PUBLISHED_MINUTE = "2026-12-20 05:17"                 # "as of ... UTC" in #184's body
REPO, WINDOW_DAYS = "DanielDziubecki/job-radar", 7    # the product; friction.yml window_days
ISSUES, MEDIAN, P90, COUNT = 37, 3, 4, 79             # "median of 3 ... (p90 4) on the 37 issues", "Count: 79"
EVIDENCE = [  # #184's evidence table, newest last: id, "MM-dd HH:mm" UTC, issue, stage, outcome, trace
    ("01a28efc-f8df-7f2c-8ea0-5dba8618eb62", "12-19 15:47", 70, "reviewer", "rounds_out", ""),
    ("01a28f21-3079-78be-aaf9-ff83d7de0059", "12-19 16:27", 88, "reviewer", "changes", ""),
    ("01a28f5f-4568-73ca-b13b-f4d53d47792e", "12-19 17:35", 64, "reviewer", "changes", ""),
    ("01a28fa2-4aa8-7e6c-a66e-94d2d200da27", "12-19 18:48", 65, "reviewer", "changes", ""),
    ("01a2901b-2f1d-703d-8675-7f4416725a14", "12-19 21:00", 67, "reviewer", "changes", ""),
    ("01a2901b-695a-75b7-8d11-52d03a907930", "12-19 21:00", 71, "reviewer", "changes", ""),
    ("01a2902f-296e-7d6d-b240-757240e0e5e4", "12-19 21:22", 67, "reviewer", "changes", ""),
    ("01a29074-225d-72f1-bc77-c7d68e4d264e", "12-19 22:37", 71, "reviewer", "changes", ""),
    ("01a29086-6fb4-7e1e-86fa-2c2c1bc7af90", "12-19 22:57", 71, "reviewer", "escalate", ""),
    ("01a290ac-279b-76f8-80ff-a506c498e8c7", "12-19 23:38", 66, "reviewer", "changes", ""),
    ("01a290cd-2999-7db5-a67d-15204dbf2b95", "12-20 00:14", 66, "reviewer", "changes", ""),
    ("01a290e0-f38f-7885-a18e-16f13cd60d58", "12-20 00:36", 66, "reviewer", "rounds_out", ""),
]

# from the code on main (see the doc's tables)
CRITIC, SYSTEM, GATE, MERGE_GATE = "reviewer", "system", "injection_gate", "merge_gate"
VERDICTS = ("approve", "changes", "escalate", "rounds_out")          # Metrics.Decision
OUTCOMES = ("changes", "escalate", "rounds_out", "approve")
SOURCES = ("model", "likely CI", "unknown")
ROUNDS_OUT = re.compile(r"The reviewer still asks for .+? after round [0-9]+ of [0-9]+ "
                        r"\(budgets\.yml loops\.review_rounds\), so the factory stopped the loop\.", re.ASCII | re.DOTALL)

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

def num(e, key):   # an integer field (JsonValue.TryGetValue<int>), or None
    v = e.get(key)
    return v if isinstance(v, int) and not isinstance(v, bool) else None

def job(e):
    v = s(e, "job_id")
    return v if v else None

def scalar_model(e):   # e["model"] is JsonValue
    return e.get("model") is not None and not isinstance(e.get("model"), (dict, list))

def is_verdict(e):     # Metrics.Decision(e, "reviewer"): no model, one of the four outcomes
    return s(e, "stage") == CRITIC and e.get("model") is None and s(e, "outcome") in VERDICTS

def quantile(xs, q):   # Metrics.Quantile: nearest rank, an actual value from the sample
    if not xs:
        return None
    xs = sorted(xs)
    return xs[min(max(math.ceil(q * len(xs)), 1), len(xs)) - 1]

def show(v):
    return "-" if v is None else f"{v:g}" if isinstance(v, float) else str(v)

p = argparse.ArgumentParser(description="replays #184's loop_rounds window from events.jsonl, read-only")
p.add_argument("--log", required=True)
p.add_argument("--after", required=True, help="shas with the ADR-097 commit and STAGE=mvp, one per line")
p.add_argument("--before", required=True, help="shas on main that fail either test, one per line")
a = p.parse_args()

def shas(path):
    with open(path, "r", encoding="utf-8") as f:
        return {line.strip().lower() for line in f if line.strip()}

after, before = shas(a.after), shas(a.before)

def bad_constant(c):   # json.loads accepts NaN, Infinity and -Infinity by default; JSON doesn't
    raise ValueError(c)

events, skipped = [], 0
with open(a.log, "r", encoding="utf-8", errors="replace") as f:
    for line in f:
        if not line.strip():                   # a blank line is not JSON either
            skipped += 1
            continue
        try:
            e = json.loads(line, parse_constant=bad_constant)   # NaN/Infinity: not JSON, skipped
        except (ValueError, RecursionError):   # RecursionError: nested past the decoder's limit
            skipped += 1
            continue
        if not isinstance(e, dict) or ts(e) is None:
            skipped += 1
            continue
        e["#line"] = len(events)               # file order, as EventReader reads it
        events.append(e)

# 1. the judge event behind #184's body (FrictionIssues.Event: its ts is the judge's now)
judge = [e for e in events if s(e, "stage") == "judge" and s(e, "repo") == JUDGE_REPO and num(e, "issue") == JUDGE_ISSUE
         and s(e, "outcome") in ("friction_opened", "friction_updated") and s(e, "reason") == JUDGE_REASON
         and utc(ts(e), "minute") == PUBLISHED_MINUTE]
if len(judge) != 1:
    sys.exit(f"skipped lines: {skipped}\nthe judge event could not be found: {len(judge)} events match "
             f"{JUDGE_REPO}#{JUDGE_ISSUE}, '{JUDGE_REASON}' at {PUBLISHED_MINUTE} UTC (need exactly 1)")
now = ts(judge[0])
start = now - WINDOW_DAYS * TPD
print(f"judge event {judge[0].get('id')} ({judge[0].get('outcome')}); window [{utc(start)}, {utc(now)})")
print(f"skipped lines: {skipped}")

# 2. the judge's input: Detectors.Find drops tick waits and judge events; MetricLimits keeps the
#    product's events with issue > 0 in time order (stable); Metrics.Loops counts each judged
#    issue's verdicts with ts < now; an issue is judged when one of them is in [start, now)
mine = [e for e in events if not (s(e, "stage") == "tick" and s(e, "outcome") == "waits") and s(e, "stage") != "judge"
        and s(e, "repo") == REPO and (num(e, "issue") or 0) > 0]
mine.sort(key=ts)
def inw(e):
    return start <= ts(e) < now
by_issue = {}
for e in mine:
    by_issue.setdefault(num(e, "issue"), []).append(e)
judged = {n: [e for e in es if is_verdict(e) and ts(e) < now] for n, es in by_issue.items()}
judged = {n: v for n, v in judged.items() if any(inw(e) for e in v)}
rounds = [len(v) for v in judged.values()]
against = [e for e in mine if is_verdict(e) and s(e, "outcome") != "approve" and inw(e)]   # LoopLimits' Verdicts
median, p90 = quantile(rounds, 0.5), quantile(rounds, 0.9)
print(f"judged issues: {len(judged)}; rounds median {show(median)}, p90 {show(p90)}; "
      f"non-approve verdicts in the window (the finding's Count): {len(against)}")

# 3. is this #184's window? the four numbers and the 12 newest verdicts must be what #184 shows
problems = []
for name, got, want in (("judged issues", len(judged), ISSUES), ("median", median, MEDIAN), ("p90", p90, P90), ("count", len(against), COUNT)):
    if got != want:
        problems.append(f"{name} {show(got)}, #184 shows {want}")
newest = [(s(e, "id"), utc(ts(e), "evidence"), num(e, "issue"), s(e, "stage"), s(e, "outcome"), s(e, "trace_id") or "")
          for e in against[-len(EVIDENCE):]]
FIELDS = ("id", "minute", "issue", "stage", "outcome", "trace")
if len(newest) < len(EVIDENCE):
    problems.append(f"the log has {len(newest)} of #184's {len(EVIDENCE)} evidence rows")
for i, want in enumerate(EVIDENCE):
    got = newest[i - len(EVIDENCE) + len(newest)] if i >= len(EVIDENCE) - len(newest) else None
    if got is None:
        problems.append(f"evidence row {i + 1} ({want[0]}) missing")
    elif got != want:
        diff = ", ".join(f"{k} {show(g) or '-'} (#184: {w or '-'})" for k, g, w in zip(FIELDS, got, want) if g != w)
        problems.append(f"evidence row {i + 1} ({want[0]}): {diff}")
verified = not problems
print("verified: the window matches #184" if verified else "NOT VERIFIED: " + "; ".join(problems))

# 4. what each job holds: a verdict is tied to its run only by repo, issue and a non-empty job_id
jobs = {}
for e in mine:
    if job(e):
        jobs.setdefault((num(e, "issue"), job(e)), []).append(e)
def in_job(e, test):
    return [x for x in jobs.get((num(e, "issue"), job(e)), []) if test(x)] if job(e) else []
def runs_of(e):
    return in_job(e, lambda x: s(x, "stage") == CRITIC and scalar_model(x))   # StageRunner.Finish's run event

def shape(e):   # the AC2 rows a verdict's logged shape can come from
    key = (s(e, "actor"), s(e, "outcome"), s(e, "from_status"), s(e, "to_status"))
    if key == (CRITIC, "changes", "in-review", "in-dev"):
        return "a|d"
    if key == (CRITIC, "escalate", "in-review", "needs-human"):
        # row (b) always starts with HumanBrief.RoundsOut's sentence; a model's own brief (row (a),
        # HumanBrief.Escalated) could too, so the text is consistent with (b), never proof of it
        m = ROUNDS_OUT.match(s(e, "summary") or "")
        return "a|b" if m else "a"
    if key == (SYSTEM, "rounds_out", "in-review", "ready-to-merge"):
        return "b|d"
    if key == (CRITIC, "approve", None, None):
        return "c"
    return "unclassified"

def source(e):
    if not job(e):
        return "unknown"
    runs = runs_of(e)
    if len(runs) == 1:
        return "model"
    if not runs and shape(e) in ("a|d", "b|d") and not in_job(e, lambda x: s(x, "stage") == GATE):
        return "likely CI"
    return "unknown"

def order(e):   # time, then file order
    return (ts(e), e["#line"])

def approve_kind(e):
    if not job(e):
        return "other approve"
    if shape(e) != "c":                                     # not ReviewRun.FinishAsync's shape
        return "unpaired"
    approves = in_job(e, lambda x: is_verdict(x) and s(x, "outcome") == "approve")
    outs = in_job(e, lambda x: is_verdict(x) and s(x, "outcome") == "rounds_out")
    if len(approves) == 1 and not outs:
        return "other approve"
    # ADR-097's record: one approve after the job's one model rounds_out of row (b)'s shape
    if (len(approves) == 1 and len(outs) == 1 and shape(outs[0]) == "b|d" and source(outs[0]) == "model"
            and order(outs[0]) < order(e)):
        return "approve-after-rounds_out"
    return "unpaired"

def trace(e):
    own = s(e, "trace_id")
    if s(e, "outcome") == "approve":
        return own or "trace unavailable"
    runs = runs_of(e)
    return (s(runs[0], "trace_id") or "trace unavailable") if len(runs) == 1 else "trace unavailable"

def cohort(e):   # code provenance of the job's single reviewer model run (factory_sha)
    if source(e) != "model":
        return "unknown"
    sha = (s(runs_of(e)[0], "factory_sha") or "").strip().lower()
    return "after" if sha in after and sha not in before else "before" if sha in before and sha not in after else "unknown"

# 5. one row per verdict of each judged issue, up to the window's end
print("ts | issue | in window | outcome | actor | AC2 row | source | kind | job_id | trace | cohort")
table, cohorts = {}, {}
for n, verdicts in sorted(judged.items()):
    row = {"total": len(verdicts), "before window": sum(1 for e in verdicts if ts(e) < start), "unclassified": 0,
           "approve-after-rounds_out": 0, "other approve": 0, "unpaired": 0, "likely CI rows": 0}
    split = {(o, src): 0 for o in OUTCOMES for src in SOURCES}
    seen = []
    for e in verdicts:
        o, src, sh = s(e, "outcome"), source(e), shape(e)
        kind = approve_kind(e) if o == "approve" else "unclassified" if sh == "unclassified" else o
        split[(o, src)] += 1
        if sh == "unclassified":
            row["unclassified"] += 1
        if o == "approve":
            row[kind] += 1
        if src == "likely CI":
            row["likely CI rows"] += 1
        c = cohort(e)
        if src == "model":
            seen.append(c)
        print(f"{utc(ts(e))} | #{n} | {'yes' if inw(e) else 'no'} | {o} | {show(s(e, 'actor'))} | {sh} | {src} | {kind} | "
              f"{show(job(e))} | {trace(e)} | {c}")
    row["split"] = split
    table[n] = row
    cohorts[n] = ("no model verdict" if not seen else "all-after" if all(c == "after" for c in seen)
                  else "all-before" if all(c == "before" for c in seen) else "mixed/unknown")

# 6. per issue: totals, the split, the two counters, the pointers
def counters(n):
    # EventReader.MovesSinceHuman reads the file in order: every event of the issue with a to_status
    moves = [e for e in events if s(e, "repo") == REPO and num(e, "issue") == n and ts(e) < now
             and e.get("to_status") is not None and not isinstance(e.get("to_status"), (dict, list))]
    exits = [e["#line"] for e in moves if s(e, "from_status") == "needs-human"]
    since = exits[-1] if exits else -1
    verdicts = sum(1 for e in judged[n] if e["#line"] > since)
    budget = sum(1 for e in moves if e["#line"] > since and s(e, "from_status") == "in-review" and s(e, "to_status") == "in-dev"
                 and s(e, "outcome") != "conflicts_with_main")
    return verdicts, budget

def pr_of(n):
    es = [e for e in by_issue[n] if ts(e) < now]
    prs = sorted({num(e, "pr") for e in es if is_verdict(e) and s(e, "outcome") == "approve" and num(e, "pr") is not None})
    if len(prs) == 1:
        return f"pr {prs[0]} (approve)"
    gates = sorted({num(e, "pr") for e in es if s(e, "stage") == MERGE_GATE and num(e, "pr") is not None})
    if not prs and len(gates) == 1:
        return f"pr {gates[0]} (merge_gate)"
    return "pr unavailable"

cells = " | ".join(f"{o} {'/'.join(x.replace('likely CI', 'CI') for x in SOURCES)}" for o in OUTCOMES)
print(f"issue | rounds | before window | {cells} | approve-after-rounds_out | other approve | unpaired | unclassified | "
      "verdicts since last needs-human exit | review budget counter (EventReader.MovesSinceHuman in-review→in-dev, merge-conflict send-backs excluded) | "
      "without likely CI | without approve-after-rounds_out | cohort | pr")
no_ci, no_pair, neither = [], [], []
for n, row in table.items():
    v, b = counters(n)
    ci, pair = row["likely CI rows"], row["approve-after-rounds_out"]
    no_ci.append(row["total"] - ci)
    no_pair.append(row["total"] - pair)
    neither.append(row["total"] - ci - pair)
    split = " | ".join("/".join(str(row["split"][(o, src)]) for src in SOURCES) for o in OUTCOMES)
    print(f"#{n} | {row['total']} | {row['before window']} | {split} | {pair} | {row['other approve']} | {row['unpaired']} | "
          f"{row['unclassified']} | {v} | {b} | {row['total'] - ci} | {row['total'] - pair} | {cohorts[n]} | {pr_of(n)}")

# 7. alternative views (not proposed limits): every judged issue stays, even with 0 rounds left
print(f"as counted (Metrics.Loops): median {show(median)}, p90 {show(p90)}")
for name, xs in (("without likely-CI rows", no_ci), ("without approve-after-rounds_out records", no_pair), ("without both", neither)):
    print(f"alternative view, not a proposed limit, {name}: median {show(quantile(xs, 0.5))}, p90 {show(quantile(xs, 0.9))} "
          f"on {len(xs)} issues")

# 8. code provenance per issue (factory version, not proof that the reviewer received MvpBrief)
for group in ("all-after", "all-before", "mixed/unknown", "no model verdict"):
    xs = [table[n]["total"] for n in table if cohorts[n] == group]
    print(f"cohort {group}: {len(xs)} issues, rounds median {show(quantile(xs, 0.5))}")
totals = {src: sum(r["split"][(o, src)] for r in table.values() for o in OUTCOMES) for src in SOURCES}
print("verdicts by source: " + ", ".join(f"{k} {totals[k]}" for k in SOURCES)
      + f"; unclassified {sum(r['unclassified'] for r in table.values())}")
PY
```

What it does, in order:

1. **The judge event.** Exactly one event with `stage` `judge`, `repo` `DanielDziubecki/ai-factory`,
   `issue` 184, `outcome` `friction_opened` or `friction_updated`, `reason`
   `metric:loop_rounds:reviewer:DanielDziubecki/job-radar count 79` and a `ts` in the UTC minute
   2026-12-20 05:17. With 0 or several it stops: "the judge event could not be found: N events
   match …". Its `ts` is `now`; timestamps are compared in whole 100 ns ticks, as in #112 and #149.
2. **The judge's numbers.** The same filters as `Detectors.Find`/`MetricLimits`, then
   `Metrics.Loops`: judged issues, nearest-rank median and p90 of their rounds, and the Count
   (`Verdicts("changes", "escalate", rounds_out)` in [from, now)).
3. **Is this #184's window?** It compares 37, 3, 4 and 79 and the 12 newest Count events (id,
   minute, issue, stage, outcome, trace) with #184 and prints `verified: the window matches #184` or
   `NOT VERIFIED:` with every difference: each aggregate that differs, and each evidence row that
   is missing or differs, by its position, its #184 id and the fields that differ (ours, then
   #184's). A rotated or cut log can keep the judge event and still be
   another window.
4. **One row per verdict** of each judged issue, up to the window's end: ts, issue, in window or
   not, outcome, actor, the possible AC2 rows (`a|d`, `a` (an escalate without the `RoundsOut` opening), `a|b` (an
   escalate with it: consistent with (b), not proof), `b|d`, `c`, or `unclassified`), source
   (`model`, `likely CI`, `unknown`), kind (for approves: `approve-after-rounds_out`,
   `other approve` or `unpaired`), `job_id`, trace and cohort.
   - **approve-after-rounds_out**: the approve has row (c)'s shape (actor reviewer, no move), and
     its job (same repo, issue, non-empty `job_id`) has exactly one approve and exactly one
     `rounds_out`; that `rounds_out` has row (b)'s shape (actor system, in-review → ready-to-merge),
     is model-sourced, and comes **before** the approve (by `ts`, then file order). A job with one
     approve and no `rounds_out` is `other approve`; any other mix (a later `rounds_out`, one of
     another shape or source, several approves, an approve of another shape) is `unpaired` and stays
     in every alternative view. A pair is never
     matched by `head_sha` (the `rounds_out` has none).
   - **trace**: an approve's own `trace_id`; for `changes`, `escalate` and `rounds_out` the
     `trace_id` of the job's unique reviewer run; else `trace unavailable`.
   - **cohort**: `after`, `before` or `unknown` (above). A verdict that isn't model-sourced is
     `unknown`.
5. **One row per judged issue**: its total rounds, those before the window, a split by outcome ×
   source (`model/CI/unknown`), the three approve kinds, `unclassified`, two separately labelled
   counters, the issue's rounds without likely-CI rows and without approve-after-rounds_out
   records, its cohort (`all-after`, `all-before`, `mixed/unknown`, `no model verdict`), and a PR
   pointer.
   - **verdicts since last needs-human exit**: the issue's verdicts after its last event (in file
     order, as `EventReader` reads it) with `from_status` `needs-human`.
   - **review budget counter (EventReader.MovesSinceHuman in-review→in-dev, merge-conflict
     send-backs excluded)**: what `IssueStage.Decide` counts for the bound.
   - **pr**: the approve's `pr` when one PR number appears on the issue's approves; else a
     `merge_gate` event's `pr` (`MergeGateRun` writes it) when exactly one PR number appears on the
     issue's merge_gate events; else `pr unavailable`.
6. **Alternative views, not proposed limits**: the median and p90 without likely-CI rows, without
   approve-after-rounds_out records, and without both. Every judged issue stays in, even with 0
   rounds left, so the population is still `Metrics.Loops`' own. Unknown-source rows stay in all of
   them.
7. **Cohort medians**: the median rounds of the all-after, all-before, mixed/unknown and
   no-model-verdict issues, and the verdict totals by source.

Blank and whitespace-only lines, unparsable lines (including a line nested past the JSON decoder's limit, `RecursionError`, and
Python's non-JSON constants `NaN`, `Infinity` and `-Infinity`, which `json.loads` accepts unless told not to), lines
that aren't a JSON object, and events without a parsable `ts` are skipped and counted in the
printed `skipped lines` total.

To see one event in full: `grep -F '01a29086-6fb4-7e1e-86fa-2c2c1bc7af90' ~/.local/state/factory/events.jsonl`.

## Missed acceptance criteria, or MVP-minor findings?

This can't be read from `events.jsonl`. A verdict's event holds its outcome and move, not the
review's findings. They are in two places:
- the **review comment** on the PR and on the issue (`OutputMarkdown.Review`: the findings with
  their severities, the acceptance criteria the reviewer marked unmet, and the trace);
- the run's **trace**: `factory diagnose --trace <trace>` (ADR-020) shows the run's observations
  and its output. Checking the prompt the model received (whether `MvpBrief` was in it) means
  opening the generation's input in Langfuse, which `factory diagnose` doesn't show.

The command prints, for each judged issue, its PR number (or `pr unavailable`) and for each verdict
its trace (or `trace unavailable`), so a human can read them. This spike classifies no finding.

### How the command was checked

With Python 3.12 and git 2.43, against hand-written `events.jsonl` files in a temp dir. For the
replay, the sha files were written by hand: `a…a` (40 × `a`) as after and `b…b` as before. The
list builder was checked separately (below). Every log has the same judge line: `id` `judge-184`,
`ts` `2026-12-20T05:17:12.3456784Z`, `stage` `judge`, `actor` `system`, the repo, issue 184, outcome
`friction_updated` and the reason above, so the window is
`[2026-12-13T05:17:12.3456784Z, 2026-12-20T05:17:12.3456784Z)`. Every other event has `repo`
`DanielDziubecki/job-radar`. A "run" is a `reviewer`/`reviewer` event with `model` `m`, outcome
`done`, a `job_id`, a `trace_id` `t-<job>` and a `factory_sha`. A "verdict" has the same `job_id`
and the shape of its AC2 row: `changes` (reviewer, in-review → in-dev), `escalate` (reviewer,
in-review → needs-human, the `RoundsOut` summary), `rounds_out` (system, in-review →
ready-to-merge, no `head_sha`), `approve` (reviewer, no move, `pr` 1000 + issue, `head_sha`,
its own `trace_id`). A "gate" is an `injection_gate`/`system`/`clean` event in the job.

**A log shaped like #184** (`baseline`):
- 30 issues, 101 … 130, judged on 2026-12-15: 8 with 2 rounds, 13 with 3, 6 with 4 and 3 with 5,
  each round its own job with a run (`b…b`), the last round an approve, the others `changes`.
- #70 with 2 and #64 with 1 earlier `changes` (`b…b`) on 2026-12-16.
- #184's 12 evidence events, with their ids, at their minutes and `:30` seconds (`:40` for the
  second 21:00 row, so the order matches), each in its own job with a run (`a…a`) at `:20`. The two
  `rounds_out` (#70 and #66) are each followed in their job by an approve, as `ReviewRun.FinishAsync`
  writes for an MVP. #88, #64, #65, #67 and #71 end with an approve in a job of their own (`a…a`).

| # | Log | Printed |
| --- | --- | --- |
| 1 | `baseline` | judged issues 37, median 3, p90 4, Count 79, `verified: the window matches #184`; verdicts by source model 116, likely CI 0, unknown 0; #66 and #70 each 4 rounds with 1 approve-after-rounds_out (their "without approve-after-rounds_out" column 3); the three alternative views median 3, p90 4 on 37 issues; cohorts all-after 5 issues (median 3), all-before 30 (3), mixed/unknown 2 (#64, #70: `b…b` then `a…a`) |
| 2 | the judge line removed | `the judge event could not be found: 0 events match DanielDziubecki/ai-factory#184, … (need exactly 1)` |
| 3 | a second judge line at `05:17:59Z` | `… 2 events match …` |
| 4 | `truncated`: the judge kept, every reviewer event of #101, #102 and #103 removed (a cut log) | judged issues 34, Count 76, `NOT VERIFIED: judged issues 34, #184 shows 37; count 76, #184 shows 79` |
| 5 | coverage #5: a `changes` in job `ci5` with no run and no gate | source `likely CI`, trace unavailable, cohort unknown; issue row `0/1/0` changes, "without likely CI" 0 |
| 6 | coverage #6 (a CI-only issue): a CI `changes` in `ci6a`, then a system `rounds_out` in `ci6b`, no run or gate in either | both `likely CI`; the `rounds_out` counted as likely-CI rounds_out (`0/1/0`); 2 rounds, "without likely CI" **0**, and #6 stays in the alternative views' population (12 issues in all three) |
| 7 | coverage #7: an approve with `job_id` `j7`, no run, no gate | source `unknown`, `other approve`, trace `t-ap-7-1` (its own), pr 2007; "without likely CI" 1: kept |
| 8 | coverage #8: a `changes` with no `job_id` | source `unknown` |
| 9 | coverage #9: gate and run (`trace_id` `t-run-9`) in `j9`, a model `rounds_out` without `head_sha`, then an approve with `head_sha` in `j9` | `rounds_out` source model, trace `t-run-9`; the approve `approve-after-rounds_out`; issue: 2 rounds, approve-after-rounds_out 1, "without approve-after-rounds_out" 1 |
| 10 | coverage #10: gate, run and two approves in `j10` | both `unpaired`, each with its own trace |
| 11 | coverage #11: a model `changes` with no `trace_id`; its run has `t-run-11` | trace `t-run-11` |
| 12 | coverage #12: a model `changes`, no approve, one `merge_gate` event with `pr` 512 | `pr 512 (merge_gate)` |
| 13 | coverage #13: two model `changes`, a model `escalate` (in-review → needs-human), a `command` `answer` needs-human → in-dev, a `pr_opened`, a `merge_gate` `conflicts_with_main` in-review → in-dev, a `pr_opened`, then a model approve with `pr` 513 | 4 rounds; "verdicts since last needs-human exit" **1**, "review budget counter" **0** (the conflict send-back excluded); `pr 513 (approve)` |
| 14 | coverage #14: a model `changes` whose run has no `factory_sha` | source model, cohort `unknown`; issue cohort `mixed/unknown` |
| 15 | coverage #15: a `changes` by actor `human` | AC2 row `unclassified`, kind `unclassified`; "unclassified 1" in the totals |
| 16 | coverage #16: a `changes` whose job has a gate event but no run | source `unknown`, not likely CI |
| 17 | coverage extra lines: `not json at all`, `[1,2]`, a reviewer event without `ts`, and a line of 100 000 `[` then 100 000 `]` | `skipped lines: 4`, no crash. `baseline` plus the same nested line (`deep`): `skipped lines: 1`, otherwise as `baseline` |
| 18 | `civariant`: `baseline` with the run of the first round of #109 … #121 removed (13 `changes` with no run and no gate) | still `verified`; source model 103, likely CI 13; as counted median 3, p90 4; without likely-CI rows median **2**, p90 4 on 37 issues; without approve-after-rounds_out median 3; without both median 2 |
| 19 | `pairing` #19: gate, run, an approve, then a system `rounds_out` in the same job (the `rounds_out` **after** the approve) | the approve `unpaired`; issue: approve-after-rounds_out 0, "without approve-after-rounds_out" 2 (kept) |
| 20 | `pairing` #20: a `rounds_out` by actor `reviewer` (no AC2 row), then an approve | the `rounds_out` `unclassified`, the approve `unpaired`; "without approve-after-rounds_out" 2 (kept) |
| 21 | `pairing` #21: a system `rounds_out` in-review → in-dev (no AC2 row), then an approve | the same: `unclassified` and `unpaired`, kept |
| 22 | `pairing` #22: a correctly shaped `rounds_out`, then an approve that carries a move (not row (c)'s shape) | the approve AC2 row `unclassified`, kind `unpaired`, kept |
| 23 | `pairing` #23: a correctly shaped model `rounds_out`, then a row (c) approve | `approve-after-rounds_out`; "without approve-after-rounds_out" 1. The `pairing` log's alternative views: median 2, p90 2 on 5 issues (only #23 lost a round) |
| 24 | `evidence`: `baseline` with the 21:00 #67 event's id changed and the 17:35 #64 event moved to 17:36, the four aggregates unchanged | `NOT VERIFIED: evidence row 3 (01a28f5f-…): minute 12-19 17:36 (#184: 12-19 17:35); evidence row 5 (01a2901b-2f1d-…): id 01a2901b-0000-… (#184: 01a2901b-2f1d-…)` |
| 25 | `blank`: `baseline` with an empty line and a whitespace-only line | `skipped lines: 2`, still `verified` |
| 26 | `constants`: the judge line, one model-free `changes` on #5, then two otherwise valid reviewer `changes` (#6, #7) with valid `ts` carrying `"x":NaN` and `"x":-Infinity` | `skipped lines: 2`; judged issues 1 (only #5), Count 1; without the two lines the same log prints `skipped lines: 0` and the same numbers |

The coverage log (cases 5 to 17 in one file) printed judged issues 12, median 1, p90 2, Count 13,
the `NOT VERIFIED` line (each of the four aggregates, then each of the 12 evidence rows with the
fields that differ), `skipped lines: 4`, "verdicts by source: model 11, likely CI 3, unknown 4;
unclassified 1" and cohorts all-after 5, mixed/unknown 1, no model verdict 6.

**The commit lists and the cohorts**, checked in throwaway git repositories:
- **Full history.** `origin/main` = pre (sandbox.env without `STAGE`) → ADR → post-prod (still no
  `STAGE`) → post-mvp (`STAGE="mvp"` added) → post-override (`STAGE="mvp"`, a comment, then a
  later `STAGE="production"`), and a branch `side` = pre → side-mvp-no-adr
  (`STAGE="mvp"` without the ADR commit). With `A` set to the ADR commit, a log whose runs carried
  pre, post-prod, post-mvp, post-override, side-mvp-no-adr, a sha the repository lacks (`d…d`), no `factory_sha`,
  and the non-hex string `$(touch /tmp/s184/pwned)`: `after.txt` held only post-mvp; `before.txt`
  held pre, post-prod and post-override (its last `STAGE` line is production, as
  `ProductRegistration.Load` reads it); side-mvp-no-adr, `d…d` and the non-hex string were in neither (unknown),
  and nothing in the non-hex string ran (no `pwned` file). The directory was mode 0700. The replay
  on that log printed cohorts per issue: #1 (pre, 4 rounds) and #2 (post-prod, 2 rounds)
  `all-before`; #3 (post-mvp, 1 round) and #4 (post-mvp, 3 rounds) `all-after`; #5 (post-prod then
  post-mvp) and #6 … #9 (side, no sha, missing sha, non-hex) `mixed/unknown`; #10 (post-override,
  2 rounds) `all-before`; and "cohort all-after: 2 issues, rounds median 1", "cohort all-before:
  3 issues, rounds median 2", "cohort mixed/unknown: 5 issues, rounds median 1".
- **The ADR commit missing.** With `A` set to a commit the repository lacks, the subshell stopped at
  `git cat-file` (exit 128), `lists-ok` was not written, and the replay line didn't run.
- **origin/main missing.** A full clone of a three-commit repository (pre, ADR, mvp) with
  `refs/remotes/origin/main` deleted: the subshell printed `origin/main can't be resolved: git fetch
  origin main first`, exited 1 and wrote no `lists-ok`. The same clone with `origin/main` present
  wrote `after.txt` = mvp and `before.txt` = pre, then `lists-ok`.
- **Partial clone.** `git clone --filter=blob:none --no-checkout` of the same repository: the
  subshell printed `partial clone: Git could fetch missing objects; use a full clone`, exited 1
  before any object lookup, and wrote no `lists-ok`. In that clone, without the guard,
  `git show <mvp>:products/job-radar/sandbox.env` succeeded by fetching from the promisor remote
  (the object files went from 4 to 8): the fetch the guard prevents. With `GIT_NO_LAZY_FETCH=1` the
  same lookup failed (`could not fetch … from promisor remote`, exit 128) and fetched nothing.
- **Shallow history.** The same repository cloned with `git clone --depth=1`, then
  `git fetch --depth=1 origin tag adr`: both ADR and post-mvp are present, but
  `git merge-base --is-ancestor ADR post-mvp` exits 1. The subshell stopped at the
  `--is-shallow-repository` test (exit 1), and no `lists-ok` was written.

## Findings

From #184 alone, and nothing else:

- **At least one of the 79 is a model's verdict**: the 22:57 `escalate` on job-radar#71. CI can't
  write it. Its summary is consistent with a bounded escalation at round 3 of 3 with a blocker
  (row (b)), but a model-written brief (row (a)) can open the same way, so whether it had a blocker
  is not available to the developer until someone reads the linked review.
- **The 15:47 `rounds_out` on job-radar#70 was written by code that judged job-radar as production**
  (its summary is the held text `Decide` writes only when the product isn't an MVP): pre-ADR-097
  code, or a checkout without `STAGE="mvp"`, whether by a model or by CI.
- **The nine `changes` and the 00:36 `rounds_out` can be the reviewer or red CI**: their source is
  not available to the developer. If any is CI (row (d)), it counts as a round although no model
  judged anything.
- **Only a model's MVP `rounds_out` counts twice.** When a model review's last round ends in a
  `rounds_out` with no blocker (row (b)), `ReviewRun.FinishAsync` appends row (c)'s approve in the
  same job, so that issue shows at least 4 rounds for 3 reviews (check case 9). A CI send-back at
  the bound (row (d)) also logs an MVP `rounds_out`, but `SendBackForCiAsync` never calls
  `FinishAsync`, so no approve follows it and it counts once (check case 6), though no model judged
  anything. Whether #66's 00:36 `rounds_out` was a model's, and has that approve, is not available
  to the developer.
- **Whether the developer missed acceptance criteria or the reviewer asked for MVP-minor items**
  is not in the log: see the section above.

Totals over the whole window, from the command (empty until it runs on the VPS):

| Number | As counted | Without likely CI | Without approve-after-rounds_out | Without both |
| --- | --- | --- | --- | --- |
| median rounds | 3 (#184) | | | |
| p90 rounds | 4 (#184) | | | |

| Source | changes | escalate | rounds_out | approve |
| --- | --- | --- | --- | --- |
| model | | | | |
| likely CI | | | | |
| unknown | | | | |

| Cohort | Issues | Median rounds |
| --- | --- | --- |
| all-after | | |
| all-before | | |
| mixed/unknown | | |
| no model verdict | | |

Also from the command: whether the window verified, the per-issue rows with their PR and the
per-verdict traces to read.

## Follow-ups

Proposals for Daniel, not work done in this ticket:

- **Don't count CI send-backs and the MVP approve record as reviewer rounds.** `Metrics.Decision`
  counts what `SendBackForCiAsync` logs for red CI (row (d)) and the approve `ReviewRun.FinishAsync`
  appends after an MVP `rounds_out` (row (c)), so `loop_rounds` can reach 3 without three reviewer
  judgements. This changes the judge's `loop_rounds` input, which feeds a brake (friction.yml), so
  it is Daniel's call, once the command's alternative views show how much those rows contribute.
- **Check what red CI at the last review round does for an MVP.** At the bound, `ChangesResult` has
  no blocker, so `Decide` returns `rounds_out` to ready-to-merge; for an MVP that adds no attention
  label and writes no approve record. Whether the merge gate then refuses the PR on CI or on the
  missing approval should be confirmed. It touches the review loop and the merge gate
  (ADR-035/053/097), which are brakes.

This document proposes no change to `loop_rounds_at_least`, to `loops.review_rounds`, to any
prompt, or to how rounds are counted.
