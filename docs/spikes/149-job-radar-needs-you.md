# Spike #149: why job-radar's "Tickets that needed you" is 71%

The judge filed `metric:needs_you:DanielDziubecki/job-radar` (#149): over the 7 days up to
2026-12-19 05:17 UTC, job-radar's "Tickets that needed you" was 71% (42 questions) on 21 items,
above friction.yml's limit of 40%, with a count of 42. This document says how those numbers are
computed, which kinds of move to needs-human the factory records, how #149's 12 quoted events
classify, and what the record can and cannot say about whether ADR-086 stopped the plan critic's
exhausted loops. It is read from the code on `main`. The developer who wrote it could not read the
VPS's `events.jsonl`, Langfuse or job-radar's issues, so every value only the VPS holds is written
**not available to the developer**, next to the read-only command that prints it. No number here
is estimated.

This spike changed no threshold, budget, transition rule, prompt, schema, script or code. The only
file it adds is this one: `factory/config/friction.yml`, `budgets.yml`, `transitions.yml`,
`factory/**`, `scripts/**` and `src/**` are untouched.

## How #149's numbers are computed

**The window.** `factory judge` (`src/Factory.Cli/JudgeCommand.cs`) takes `now` once and calls
`Detectors.Find` (`src/Factory.Core/Friction/Detectors.cs`) with every event in the log. `Find`
first drops the tick's journaled waits (`EventReader.IsWait`: `stage` `tick`, `outcome` `waits`)
and every event with `stage` `judge`, then sets `from = now − friction.yml window_days` (7) and
passes all of what is left to `Detectors.MetricLimits`.

**Per product.** `MetricLimits` keeps the events with an `issue` above 0 and a non-empty `repo`,
groups them by `repo`, orders each group by `ts`, and calls `Metrics.Window(events, [], from, now)`
(`src/Factory.Core/Ui/Metrics.cs`). `Window` counts the events in **[from, now)**: its `In()` is
`t >= from && t < to`. (This differs from the other detectors, which use `(from, now]`.)

**The share: 71% is asked ÷ active.**
- An **active** issue has at least one *run* in the window. `Metrics.IsRun` defines a run: the
  event has a `stage` that is not a chat (`IssueChat.IsChat`: `issue_chat`, `idea_chat`,
  `inbox_brief`, `inbox_chat`) and either has `model` set or has `outcome` `crashed`.
- An **asked** issue is an active issue with at least one event in the window whose `to_status` is
  `needs-human`.
- `needs_you` is `asked / active`, shown with `ToString("0%")`; its sample is the number of active
  issues (21 in #149). friction.yml `detectors.metrics.needs_you_above` is 0.4, and a finding needs
  the sample to be at least `min_sample` (10).

**The two counts of moves differ.**
- Window's **"(N questions)"** counts the moves to needs-human in the window **on active issues
  only** (`asks`).
- The finding's **Count** is `Metrics.Against(events, "needs_you", from, now).Count`: **every**
  in-window move to needs-human of the product, on any issue, active or not. `MetricLimits` uses
  `Against` both as the evidence and as the count.

So a move on an issue with no run in the window (a deploy's `rollback_failed`, a status repair, a
merge gate stop on an issue whose last run was older) counts in the Count but not in "questions".
In #149 both are 42; that they agree is a property of this window, not a rule.

**What #149 shows.** `FrictionIssues.Body` (`src/Factory.Core/Friction/FrictionIssues.cs`) lists the
newest `evidence_max` (12) of the evidence, and prints `now` only to the minute ("as of 2026-12-19
05:17 UTC"). `FrictionIssues.Event` writes one judge event per issue opened or updated: `stage`
`judge`, `actor` `system`, `repo` `DanielDziubecki/ai-factory`, `issue` 149, `outcome`
`friction_opened` or `friction_updated`, `reason` `metric:needs_you:DanielDziubecki/job-radar
count 42`, and `ts` = the judge's exact `now`. That event is how the command below recovers the
exact window, as `docs/spikes/112-issue-chat-cost-outliers.md` does.

## What the log records about a move to needs-human

Every move to needs-human is an event with `to_status: needs-human`. Who writes it:

- **A stage's result** (`IssueStage.Decide`, then `IssueStage.ApplyAsync`,
  `src/Factory.Core/Stages/IssueStage.cs`): `stage` = the role, `actor` = the role (or `system`
  when the caller passes it), `outcome` = the verdict, `summary` = `HumanBrief.Clean(decision.Summary)`.
  `ApplyAsync` writes the decision's `Summary`, **never its `Reason`**. The move has no `model` and
  no `factory_sha`; its `job_id` is stamped by `EventLog.Append`.
- **A loop that ran out**: `Decide` turns the last bounded `changes` into `escalate` with
  `Summary = HumanBrief.RoundsOut(...)`, whose fixed text starts
  `The <stage> still asks for <on> after round N of M (budgets.yml loops.<bound>), so the factory stopped the loop.`
  (`src/Factory.Core/Stages/HumanBrief.cs`). It is logged with the same `stage`, `actor` and
  `outcome` (`escalate`) as a stage's own question, so **only the summary tells them apart**.
- **A stage's own question**: `Summary = HumanBrief.Escalated(role, output)`: the model's `brief`,
  else "It asks: " and its question, else the fixed "The <stage> asked a question it can't settle
  alone…".
- **The run itself** is a separate event written by `StageRunner` (`src/Factory.Core/Stages/StageRunner.cs`)
  with `model` and `factory_sha` set. The tick gives each stage one `job_id`
  (`TickCommand.RunStageAsync`, `EventLog.NewJobId`), which `EventLog.Append` stamps on every event
  of that stage, so the move is tied to its run by `job_id`.

**Kinds of move.** Each row is one logged (stage or actor, outcome, summary test) and maps to one
kind. "Code" says which code writes it on `main`.

| Stage | Actor | Outcome | Summary test | Kind | Rule or code |
| --- | --- | --- | --- | --- | --- |
| `plan_critic` | `plan_critic` | `approve` | any | required-by-rule | transitions.yml `{from: plan-review, to: needs-human, by: plan_critic, on: approve}  # the plan waits for /approve` |
| `ux_designer` | `ux_designer` | `done` | any | required-by-rule | transitions.yml `{from: design, to: needs-human, by: ux_designer, on: done}  # the design always waits for Daniel` (written by `DesignRun` in `src/Factory.Core/Stages/Design.cs`) |
| a role (`triage`, `idea_planner`, `plan_critic`, `refiner`, `spec_critic`, `ux_designer`, `developer`, `reviewer`) | the same role | `escalate` | starts with the `HumanBrief.RoundsOut` text, naming the same stage | loop ran out | transitions.yml `bound: plan_rounds` / `spec_rounds` / `review_rounds` rows; `IssueStage.Decide` |
| the same | the same | `escalate` | any other non-empty summary | stage's own question | transitions.yml `on: escalate` rows (triage, idea_planner, plan_critic, refiner, spec_critic, ux_designer, developer, reviewer); `HumanBrief.Escalated` |
| the same | the same | `escalate` | no summary | undecided | events written before ADR-052 or without a brief: the record can't tell |
| a role | `system` | `no_output` | any | system stop | transitions.yml `on: no_output` rows (ADR-046); `IssueStage.NoOutput`, `StageCommand` |
| a role | `system` | `ticket_budget_exceeded` | any | system stop | transitions.yml `on: ticket_budget_exceeded` rows (ADR-040); `IssueStage.OverBudget` |
| a role | `system` | `injection_suspected` | any | system stop | transitions.yml `on: injection_suspected` rows (ADR-024); `IssueStage.Stopped` |
| `developer`, `ux_designer` | `system` | `checks_failed` | any | system stop | transitions.yml `{from: in-dev, …, on: checks_failed}`, `{from: design, …, on: checks_failed}`; `DevelopmentRun.FinishAsync`, `DesignRun` |
| `merge_gate` | `system` | `checks_failed`, `not_mergeable` | any | system stop | transitions.yml `{from: in-review, to: needs-human, by: system, on: checks_failed}` / `not_mergeable`; `MergeGateRun.MoveAsync` (`src/Factory.Core/Attention/MergeGateRun.cs`) |
| `deploy` | `system` | `rollback_failed` | any | system stop (a production intervention, never avoidable) | transitions.yml `{from: merged, to: needs-human, by: system, on: rollback_failed}`; `DeployRun` (`src/Factory.Core/Deploy/DeployRun.cs`) |
| `status_repair` | `system` | `status_restored` | any | status repair: counted in the evidence, but it re-applies a status the log already recorded, so it is not a new decision | `StatusRepair.RunAsync` (`src/Factory.Core/Stages/StatusRepair.cs`) |
| anything else | | | | unclassified | |

Notes on the table:
- transitions.yml also lists `ready-to-merge → needs-human` on `attention` and `high_risk`. The
  merge gate doesn't use them: its hold (`MergeGateRun.HoldAsync`, outcome `attention`) adds the
  `attention:needs-human` label and logs the event with **no `to_status`**, so a hold is never
  counted in `needs_you`. The command leaves them unclassified if they ever appear.
- A `rounds_out` that goes on (ADR-053) moves to `ready` or `ready-to-merge`, not needs-human, so
  it never counts here.
- A `RoundsOut` match is the best evidence the log holds, not proof: a model's own brief could in
  theory start with the same words.

**Avoidable or required.** A move is *avoidable* when a loop ran out, or when a stage asked
something its inputs or Daniel's earlier answers already settled. It is *required* when it is
required-by-rule, or a question on scope, security, data, money or public contracts. Whether a
stage's own question was settled already can't be read from the log: those stay **undecided from
the record** until someone reads the question on the issue.

## The 12 events #149 quotes

Classified from #149 alone (its table and its text excerpts). The kind follows the table above.

| Event id | Time (UTC) | Issue | Stage | Outcome | Kind | Why |
| --- | --- | --- | --- | --- | --- | --- |
| `01a289a0-f268-7e5d-b736-39fbc7150b75` | 12-18 14:49 | job-radar#57 | plan_critic | escalate | loop ran out | "still asks for changes after round 2 of 2 (budgets.yml loops.plan_rounds)" |
| `01a289b2-0b41-7691-b132-0164f2679bc5` | 12-18 15:07 | job-radar#57 | plan_critic | escalate | loop ran out | same text |
| `01a289bb-73fa-7894-93b9-69ced506f7e8` | 12-18 15:18 | job-radar#57 | plan_critic | escalate | loop ran out | same text |
| `01a289ce-4b46-78ed-82b6-800a2acda06d` | 12-18 15:38 | job-radar#58 | idea_planner | escalate | stage's own question | its own brief: wait for #57 to merge (dependency order) |
| `01a289d1-88fb-73d0-9947-3ebc01866a40` | 12-18 15:42 | job-radar#57 | plan_critic | escalate | loop ran out | same text |
| `01a28a68-ac48-7b6d-9036-12923e53be2f` | 12-18 18:27 | job-radar#57 | plan_critic | escalate | loop ran out | same text |
| `01a28a74-d656-714c-9e4d-e5c969b1c36d` | 12-18 18:40 | job-radar#57 | plan_critic | escalate | loop ran out | same text |
| `01a28a89-15f0-7b17-819c-68184419748c` | 12-18 19:02 | job-radar#57 | plan_critic | escalate | loop ran out | same text |
| `01a28ab5-2aaa-72b0-bb87-827820972043` | 12-18 19:50 | job-radar#57 | plan_critic | escalate | loop ran out | same text |
| `01a28ad8-be3d-7541-9b14-e88fb8e16a96` | 12-18 20:29 | job-radar#57 | plan_critic | escalate | loop ran out | same text |
| `01a28aeb-b438-718c-91f0-d11e53c977ce` | 12-18 20:50 | job-radar#57 | plan_critic | approve | required-by-rule | the `approve` rule; its summary reads as `HumanBrief.Escalated`'s fallback sentence, but the move is the approve rule whatever its brief says |
| `01a28b0f-1c99-729b-bb62-946e090d5253` | 12-18 21:29 | job-radar#57 | plan_critic | approve | required-by-rule | same |

The other 30 of the 42 events, and the 21 active and 15 asked issues behind 71%, are **not
available to the developer**: #149 doesn't list them. The command below prints them.

## When ADR-086 went live

ADR-086 (docs/DECISIONS.md, accepted 2026-12-18) put the blocker test ("could the planner fix it
only by changing which tickets exist, what each one delivers, or their order?") into
`factory/prompts/plan-critic.md`. The commit that changed the prompt is
**`7f284c08d2f391a62320af1bde8c646e4c87f0c7`** (2026-12-18 20:44:07 UTC, "wip: the plan critic
keeps spec-level findings out of its blockers"; `git log -- factory/prompts/plan-critic.md`). It
reached `main` with the merge of PR #147, **`b3ac694a3e90b2a2b67bc88440dc89d9f493299c`**
(2026-12-18 20:52:43 UTC), together with `c6812db` (the ADR text and a test).

A run's provenance is decided from the `factory_sha` its run event recorded (`StageRunner`:
`FactoryVersion.Sha`, the VPS checkout's `git rev-parse HEAD`), never from the clock, because a
merge reaches the live factory only when the VPS checkout is pulled:
- **after**: the sha has `7f284c0` as an ancestor (`git merge-base --is-ancestor`), whether or not
  the sha is on `main`: a local branch or an unmerged checkout that contains the ADR counts;
- **before**: the sha is in `main`'s history and git says it lacks `7f284c0`;
- **unknown**: the move has no `job_id`, no run in its job, a run without a `factory_sha`, runs
  with several different shas, a sha the checkout doesn't have, or a sha off `main` that lacks
  `7f284c0` (it may carry the change under another commit).

A move's **run** is an event with a `model` of the same product (`repo` job-radar) and the same
`issue`, with the same `job_id`, logged at any time, in the window or out of it (a run before the
window still tells which code the move came from). Events without an `issue`, or of another issue
or another repo, never supply provenance, even when they share the move's `job_id`.

So the two plan_critic approves at 20:50 and 21:29 may be before or after: 20:50 UTC is before
the merge, 21:29 is after it, but neither time says what the VPS was running. Each move's
before/after status is **not available to the developer**: the command below prints it.

## The command that fills it in

Run on the VPS. It needs only `python3` (Ubuntu ships it), runs with `python3 -I`, imports only
the standard library, opens the log and the two sha files read-only, makes no network call and
writes nothing. Everything it matches on is written into it from #149 by hand, never read from
issue text at run time: the judge event's repo, issue, reason and published minute, the product,
the four published numbers and the 12 evidence rows.

First, the two commit lists, built from the shas the log actually recorded, run in the factory's
checkout after `git fetch`. They go into a new private directory from `mktemp -d` (mode 0700,
never a fixed name in shared `/tmp`), and the replay runs only if the lists were built: the
subshell stops at the first error, and only its last line writes the `lists-ok` marker. Each sha is
taken from the log only if it is 40 hex digits, so nothing else from the log reaches `git`.
The checkout must have full history: in a shallow clone `git merge-base --is-ancestor` can answer
"no" (exit 1) because its walk stopped at the shallow boundary, even when the sha does contain
ADR-086, which would label an *after* run *before*. So the subshell stops when
`git rev-parse --is-shallow-repository` isn't `false` (run `git fetch --unshallow` first).

```bash
A=7f284c08d2f391a62320af1bde8c646e4c87f0c7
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
  # a shallow checkout can't prove that a sha lacks ADR-086: stop rather than call it before
  test "$(git rev-parse --is-shallow-repository)" = false
  git cat-file -e "$A^{commit}"
  while read -r sha; do
    [ -n "$sha" ] || continue
    git cat-file -e "$sha^{commit}" 2>/dev/null || continue     # not in this checkout: unknown
    if git merge-base --is-ancestor "$A" "$sha"; then            # contains ADR-086, on main or not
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
python3 -I - --log "$LOG" --after "$D/after.txt" --before "$D/before.txt" <<'PY'
import argparse, json, re, sys
from datetime import datetime

# what #149 states, written in by hand (never read from issue text)
JUDGE_REPO, JUDGE_ISSUE = "DanielDziubecki/ai-factory", 149
JUDGE_REASON = "metric:needs_you:DanielDziubecki/job-radar count 42"
PUBLISHED_MINUTE = "2026-12-19 05:17"                # "as of ... UTC" in #149's body
REPO, WINDOW_DAYS = "DanielDziubecki/job-radar", 7   # the product; friction.yml window_days
ACTIVE, SHOWN, QUESTIONS, COUNT = 21, "71%", 42, 42  # "71% (42 questions) on 21 items", "Count: 42"
EVIDENCE = [  # #149's evidence table, newest last: id, "MM-dd HH:mm" UTC, issue, stage, outcome
    ("01a289a0-f268-7e5d-b736-39fbc7150b75", "12-18 14:49", 57, "plan_critic", "escalate"),
    ("01a289b2-0b41-7691-b132-0164f2679bc5", "12-18 15:07", 57, "plan_critic", "escalate"),
    ("01a289bb-73fa-7894-93b9-69ced506f7e8", "12-18 15:18", 57, "plan_critic", "escalate"),
    ("01a289ce-4b46-78ed-82b6-800a2acda06d", "12-18 15:38", 58, "idea_planner", "escalate"),
    ("01a289d1-88fb-73d0-9947-3ebc01866a40", "12-18 15:42", 57, "plan_critic", "escalate"),
    ("01a28a68-ac48-7b6d-9036-12923e53be2f", "12-18 18:27", 57, "plan_critic", "escalate"),
    ("01a28a74-d656-714c-9e4d-e5c969b1c36d", "12-18 18:40", 57, "plan_critic", "escalate"),
    ("01a28a89-15f0-7b17-819c-68184419748c", "12-18 19:02", 57, "plan_critic", "escalate"),
    ("01a28ab5-2aaa-72b0-bb87-827820972043", "12-18 19:50", 57, "plan_critic", "escalate"),
    ("01a28ad8-be3d-7541-9b14-e88fb8e16a96", "12-18 20:29", 57, "plan_critic", "escalate"),
    ("01a28aeb-b438-718c-91f0-d11e53c977ce", "12-18 20:50", 57, "plan_critic", "approve"),
    ("01a28b0f-1c99-729b-bb62-946e090d5253", "12-18 21:29", 57, "plan_critic", "approve"),
]

# from the code on main (see the doc's tables)
NEEDS_HUMAN, CRASHED, SYSTEM = "needs-human", "crashed", "system"
CHATS = {"issue_chat", "idea_chat", "inbox_brief", "inbox_chat"}   # IssueChat.IsChat: never a run
ROLES = {"triage", "idea_planner", "plan_critic", "refiner", "spec_critic", "ux_designer", "developer", "reviewer"}
ROUNDS_OUT = re.compile(r"The ([a-z ]+) still asks for .+? after round [0-9]+ of [0-9]+ "
                        r"\(budgets\.yml loops\.[a-z_]+\), so the factory stopped the loop\.", re.ASCII | re.DOTALL)
KINDS = ["required-by-rule", "loop ran out", "stage's own question", "system stop", "status repair", "undecided", "unclassified"]
PROVENANCE = ["before", "after", "unknown"]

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

def has_model(e):   # Metrics.IsRun: e["model"] is JsonValue
    return e.get("model") is not None and not isinstance(e.get("model"), (dict, list))

def is_run(e):      # Metrics.IsRun: a model ran or a stage crashed, never a chat
    stage = s(e, "stage")
    return stage is not None and stage not in CHATS and (has_model(e) or s(e, "outcome") == CRASHED)

def is_move(e):
    return s(e, "to_status") == NEEDS_HUMAN

def kind(e):        # the doc's table of moves to needs-human
    stage, actor, outcome, summary = s(e, "stage"), s(e, "actor"), s(e, "outcome"), s(e, "summary")
    if (stage, actor, outcome) in (("plan_critic", "plan_critic", "approve"), ("ux_designer", "ux_designer", "done")):
        return "required-by-rule"
    if actor == SYSTEM and ((stage in ROLES and outcome in ("no_output", "ticket_budget_exceeded", "injection_suspected"))
                            or (stage in ("developer", "ux_designer", "merge_gate") and outcome == "checks_failed")
                            or (stage == "merge_gate" and outcome == "not_mergeable")
                            or (stage == "deploy" and outcome == "rollback_failed")):
        return "system stop"
    if (stage, actor, outcome) == ("status_repair", SYSTEM, "status_restored"):
        return "status repair"
    if outcome == "escalate" and stage in ROLES and actor == stage:
        if summary is None or not summary.strip():
            return "undecided"
        m = ROUNDS_OUT.match(summary)
        return "loop ran out" if m and m.group(1) == stage.replace("_", " ") else "stage's own question"
    return "unclassified"

def percent(part, whole):   # .NET (part / whole).ToString("0%"): half away from zero
    if whole <= 0:
        return "-"
    n, d = part * 100, whole
    return f"{(2 * n + d) // (2 * d)}%"

p = argparse.ArgumentParser(description="replays #149's needs_you window from events.jsonl, read-only")
p.add_argument("--log", required=True)
p.add_argument("--after", required=True, help="shas that contain the ADR-086 commit, one per line")
p.add_argument("--before", required=True, help="shas on main that don't, one per line")
a = p.parse_args()

def shas(path):
    with open(path, "r", encoding="utf-8") as f:
        return {line.strip().lower() for line in f if line.strip()}

after, before = shas(a.after), shas(a.before)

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
        if not isinstance(e, dict) or ts(e) is None:
            skipped += 1
            continue
        events.append(e)

# 1. the judge event behind #149's body (FrictionIssues.Event: its ts is the judge's now)
judge = [e for e in events if s(e, "stage") == "judge" and s(e, "repo") == JUDGE_REPO and issue_of(e) == JUDGE_ISSUE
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
#    product's events with issue > 0, in time order (stable); Metrics.Window counts [start, now)
mine = [e for e in events if not (s(e, "stage") == "tick" and s(e, "outcome") == "waits") and s(e, "stage") != "judge"
        and s(e, "repo") == REPO and (issue_of(e) or 0) > 0]
mine.sort(key=ts)
def inw(e):
    return start <= ts(e) < now
by_issue = {}
for e in mine:
    by_issue.setdefault(issue_of(e), []).append(e)
active = [n for n, es in by_issue.items() if any(inw(e) and is_run(e) for e in es)]
asked = [n for n in active if any(inw(e) and is_move(e) for e in by_issue[n])]
questions = sum(1 for n in active for e in by_issue[n] if inw(e) and is_move(e))
against = [e for e in mine if inw(e) and is_move(e)]
shown = percent(len(asked), len(active))
print(f"active issues: {len(active)}")
print(f"asked issues: {len(asked)} ({shown} of active)")
print(f"moves to needs-human on active issues (Window's questions): {questions}")
print(f"moves to needs-human in the window (Against, the finding's Count): {len(against)}")

# 3. is this #149's window? the four numbers and the 12 newest moves must be what #149 shows
problems = []
for name, got, want in (("active issues", len(active), ACTIVE), ("share", shown, SHOWN),
                        ("questions", questions, QUESTIONS), ("count", len(against), COUNT)):
    if got != want:
        problems.append(f"{name} {got}, #149 shows {want}")
newest = [(e.get("id"), utc(ts(e), "evidence"), issue_of(e), s(e, "stage"), s(e, "outcome")) for e in against[-len(EVIDENCE):]]
if newest != EVIDENCE:
    problems.append("the newest 12 moves are not #149's 12 evidence events (id, minute, issue, stage, outcome)")
verified = not problems
print("verified: the window matches #149" if verified else "NOT VERIFIED: " + "; ".join(problems))

# 4. each move's run: the model-bearing events of the same product and issue with the same job_id
#    carry the factory_sha (StageRunner). Built from `mine`, not filtered by the window, so a run
#    before the window still counts; events without an issue, or of another issue or repo, never do.
runs = {}
for e in mine:
    if s(e, "job_id") is not None and has_model(e):
        runs.setdefault((issue_of(e), s(e, "job_id")), []).append(e)
def sha_of(run):
    v = s(run, "factory_sha")
    return v.strip().lower() if v and v.strip() else "none"
def side(sha):
    return "after" if sha in after and sha not in before else "before" if sha in before and sha not in after else "unknown"
def provenance(e):
    key = (issue_of(e), s(e, "job_id"))
    if key[1] is None or key not in runs:
        return "not tied to a run", "unknown"
    found = {sha_of(r) for r in runs[key]}
    if len(found) > 1:
        return "several: " + ",".join(sorted(found)), "unknown"
    sha = found.pop()
    return sha, "unknown" if sha == "none" else side(sha)

def show(v):
    return "-" if v is None else str(v)

print("ts | issue | stage | outcome | kind | job_id | factory_sha | provenance")
by_kind, by_side, loop_after, maybe_after = dict.fromkeys(KINDS, 0), dict.fromkeys(PROVENANCE, 0), 0, 0
for e in against:
    k = kind(e)
    sha, where = provenance(e)
    by_kind[k] += 1
    by_side[where] += 1
    if s(e, "stage") == "plan_critic" and s(e, "outcome") == "escalate":
        if k == "loop ran out" and where == "after":
            loop_after += 1
        elif k != "stage's own question" and where != "before":
            maybe_after += 1   # could be a post-ADR-086 loop ran out: provenance or summary missing
    print(f"{utc(ts(e))} | #{issue_of(e)} | {show(s(e, 'stage'))} | {show(s(e, 'outcome'))} | {k} | {show(s(e, 'job_id'))} | {sha} | {where}")
print("totals by kind: " + ", ".join(f"{k} {by_kind[k]}" for k in KINDS))
print("totals by provenance: " + ", ".join(f"{w} {by_side[w]}" for w in PROVENANCE))

# 5. did loop-ran-out plan_critic escalations come back after ADR-086?
#    Only a run that gave the critic's answer counts as ADR-086 having run: StageRunner logs
#    model and factory_sha with outcome needs_human when the model isn't listed, pi never
#    started, timed out, failed or gave no valid output; those never reached a verdict.
ANSWERED = ("done", "escalate")
pc_after = sum(1 for e in mine if inw(e) and is_run(e) and s(e, "stage") == "plan_critic" and s(e, "outcome") in ANSWERED
               and side(sha_of(e)) == "after")
print(f"plan_critic runs in the window that answered with post-ADR-086 provenance: {pc_after}; loop-ran-out plan_critic moves after ADR-086: {loop_after}; "
      f"plan_critic escalations that could be either: {maybe_after}")
if not verified:
    print("recurrence after ADR-086: undetermined (the window is not #149's)")
elif loop_after:
    print(f"recurrence after ADR-086: yes, {loop_after} loop-ran-out plan_critic move(s)")
elif maybe_after:
    print(f"recurrence after ADR-086: undetermined ({maybe_after} plan_critic escalation(s) could be a post-ADR-086 loop: provenance or summary missing)")
elif pc_after == 0:
    print("recurrence after ADR-086: undetermined (no plan_critic run in the window answered with ADR-086)")
else:
    print(f"recurrence after ADR-086: none in this window ({pc_after} plan_critic run(s) answered with ADR-086)")
PY
```

What it does, in order:

1. **The judge event.** It needs exactly one event with `stage` `judge`, `repo`
   `DanielDziubecki/ai-factory`, `issue` 149, `outcome` `friction_opened` or `friction_updated`,
   `reason` `metric:needs_you:DanielDziubecki/job-radar count 42` and a `ts` in the UTC minute
   2026-12-19 05:17. With 0 or several it stops: "the judge event could not be found: N events
   match …". Its `ts` is `now`.
2. **The judge's filters.** No tick waits, no judge events, `repo` `DanielDziubecki/job-radar`,
   `issue` above 0, the window **[now − 7 days, now)** as `Metrics.Window`'s `In()` counts it.
3. **Timestamps at full precision.** As in #112, `ts` is parsed into whole UTC 100 ns ticks
   (`Spend.Ts` keeps 7 fractional digits; Python's `datetime` keeps 6), so an event one tick from a
   bound lands on the right side. A `ts` without an offset is read as UTC, as `Spend.Ts` does
   (`AssumeUniversal`).
4. **Four labelled counts**: active issues, asked issues (with the share), Window's moves on active
   issues, and `Against`'s moves in the window.
5. **Is this #149's window?** It checks the four numbers against #149 (21, 71%, 42, 42) and the
   newest 12 moves against #149's evidence table (id, minute, issue, stage, outcome). It prints
   `verified: the window matches #149` or `NOT VERIFIED:` with every difference. A log that was
   rotated or cut can keep the judge event and still be a different window: then its numbers are
   not #149's.
6. **One row per `Against` move**: `ts`, issue, stage, outcome, kind, `job_id`, `factory_sha` (or
   `not tied to a run`, or `several: …`), and before/after/unknown. The `factory_sha` comes from
   the move's run: the events with a `model` of the same product and issue with the same `job_id`,
   at any time, in the window or out of it. Events without an `issue`, or of another issue or
   repo, never supply it. Then totals per kind and per before/after/unknown.
7. **Recurrence after ADR-086.** It counts the window's plan_critic runs with *after* provenance
   that **answered** (run outcome `done` or `escalate`). A run whose model wasn't listed, whose pi
   never started, timed out or failed, or that gave no valid output is still logged by
   `StageRunner` with `model` and `factory_sha` (outcome `needs_human`) and still counts as a run
   for the four historical counts, but it never reached a verdict, so it is no evidence that the
   revised critic ran. It also counts
   the loop-ran-out plan_critic moves with *after* provenance, and the plan_critic escalations
   that could still be one: not *before*, and either a loop ran out with *unknown* provenance, or
   no summary (`undecided`), or a pair outside the table (`unclassified`). It says **yes** when a
   confirmed one exists. It says **undetermined** when the window is not verified, when any
   escalation could still be one, or when no plan_critic run in it answered with *after*
   provenance. It says **none** only when the window is verified, plan_critic answered at least
   once with ADR-086, and every
   plan_critic escalation in the window is either *before* or a stage's own question.

Unparsable lines (including a line nested past the JSON decoder's limit, which raises
`RecursionError`, caught at both decode sites), lines that aren't a JSON object, and events without a parsable `ts` are skipped
and counted in the printed `skipped lines` total. Events without an `issue` are left out, as
`MetricLimits` leaves them out. A move whose (stage, actor, outcome) is not in the table above is
printed as `unclassified`, never guessed.

To see one event in full: `grep -F '01a28aeb-b438-718c-91f0-d11e53c977ce' ~/.local/state/factory/events.jsonl`.

### How the command was checked

With Python 3.12 and git 2.43, against hand-written `events.jsonl` files in a temp dir. For the
replay, the sha files were written by hand with one made-up sha each: `a…a` (40 × `a`) as after
and `b…b` as before; `c…c` is in neither. The list builder was checked separately (below). Every
log has the same judge line: `id` `judge-149`, `ts` `2026-12-19T05:17:12.3456784Z`, `stage`
`judge`, `actor` `system`, the repo, issue 149, outcome `friction_updated` and the reason above. So
the window is `[2026-12-12T05:17:12.3456784Z, 2026-12-19T05:17:12.3456784Z)`. Every other event
has `repo` `DanielDziubecki/job-radar`. A "run" below is an event with `model` `m`, the stage as
`stage` and `actor`, the given outcome (`done` if none is given), `factory_sha` and `job_id`. A
"move" has `to_status` `needs-human`, the same `job_id` as its run, and a `ts` 10 s after it.

**A log shaped like #149** (`baseline`):
- 19 more active issues: 101 … 119, one `refiner` run each at `2026-12-15T10:00:00Z`, sha `b…b`.
- 30 older moves: for i = 0 … 29, on issue `101 + i mod 13`, a `refiner` run (outcome `escalate`,
  sha `b…b`, job `q<i>`) at `2026-12-16T<i mod 24>:00:<i>Z`, and its `refiner`/`escalate` move
  (id `old<i>`, 0.5 s later) with summary "It asks: which option?".
- #149's 12 evidence events, with their ids at their minutes and `:30` seconds. Each has a run in
  its own job at `:20` seconds: sha `b…b` and outcome `escalate` for the ten escalations, sha
  `a…a` and outcome `done` for the two approves. The nine plan_critic escalations carry the
  `RoundsOut` summary ("The plan critic still asks for changes after round 2 of 2 (budgets.yml
  loops.plan_rounds), so the factory stopped the loop. …"). The idea_planner escalation carries
  its own brief, and the approves carry "The plan critic asked a question it can't settle alone. …".

That gives 21 active issues (101 … 119, 57, 58) and 15 asked ones (101 … 113, 57, 58).

| Log | Printed |
| --- | --- |
| `baseline` | active 21, asked 15 (71%), questions 42, count 42, `verified`; the 12 rows classified as in the table above; totals required-by-rule 2, loop ran out 9, stage's own question 31 (30 + 1); provenance before 40, after 2; "plan_critic runs in the window that answered with post-ADR-086 provenance: 2"; "recurrence after ADR-086: none in this window (2 plan_critic run(s) answered with ADR-086)" |
| the judge line removed | "the judge event could not be found: 0 events match …" |
| a second judge line at `05:17:59Z` | "… 2 events match …" |
| a second judge line at `05:18:00Z` (another minute) | as `baseline`: ignored |
| `partial`: the judge kept, moves `old0` … `old10` removed | active 21, asked 15, questions 31, count 31, `NOT VERIFIED: questions 31, #149 shows 42; count 31, #149 shows 42`; "recurrence after ADR-086: undetermined (the window is not #149's)" |
| every `a…a` run rewritten as `b…b` | `verified`, provenance after 0; "recurrence after ADR-086: undetermined (no plan_critic run in the window answered with ADR-086)" |
| `failedstart`: as the previous row, plus one plan_critic run on #57 at `2026-12-18T22:00:00Z` with sha `a…a` and outcome `needs_human` (pi never started), no move | `verified`; "… answered with post-ADR-086 provenance: 0"; "recurrence after ADR-086: undetermined (no plan_critic run in the window answered with ADR-086)". The previous revision of this command printed "none in this window (1 plan_critic run(s) ran with ADR-086)" here |
| `mixed`: the run behind the 20:29 loop-ran-out move removed, every other run kept | still `verified` (same counts, same 12 ids); provenance before 39, after 2, unknown 1; "recurrence after ADR-086: undetermined (1 plan_critic escalation(s) could be a post-ADR-086 loop: provenance or summary missing)", not "none" |
| `nosummary`: the 20:29 move without a `summary` and with `job_id` `nojob`, which has no run | `verified`; loop ran out 8, undecided 1; the same "undetermined (1 …)" line |
| `deep`: `baseline` plus one line of 100 000 `[` then 100 000 `]` | `skipped lines: 1`, otherwise as `baseline`. The previous revision stopped with `RecursionError` |

**The commit lists**, checked in throwaway git repositories:
- **Full history.** `origin/main` = pre → ADR → post, a branch `side` = ADR → off-main-desc, and a
  branch `old` = pre → off-main-no-ADR. The log's `factory_sha`s were those five commits, a sha the
  repository doesn't have, a non-hex string with a `$(…)` in it, and a broken line. `after.txt` held
  ADR, post and off-main-desc (the descendant off `main` is *after*). `before.txt` held only pre.
  off-main-no-ADR, the missing sha and the non-hex string were in neither (unknown), and nothing in
  the non-hex string ran. The directory was mode 0700. With `A` set to a commit the repository
  doesn't have, the subshell stopped at `git cat-file`, `lists-ok` was not written, and the replay
  line didn't run.
- **Shallow history.** A repository with `main` = pre → ADR → mid → post, cloned with
  `git clone --depth=1` and then `git fetch --depth=1 origin tag adr`. Both the ADR and post
  objects are present, but `git merge-base --is-ancestor ADR post` exits 1 because the shallow
  boundary hides the path. A log with post's sha: the previous revision wrote post into
  `before.txt` and `lists-ok`. This one stops at the `--is-shallow-repository` test, writes neither
  list and no `lists-ok`, so the replay doesn't run. A full clone of the same repository puts post
  in `after.txt`.

**The coverage log**, one case per row. All issues are job-radar's. "T" is `2026-12-15T10:00:00Z`,
"lo" is now − 7 days (`2026-12-12T05:17:12.3456784Z`), and "± 1 tick" changes the 7th fractional
digit. Moves without a stated `job_id` have none. Every event has an explicit `ts`, and a role's
move has that role as `actor`, unless the row says otherwise.

| Events | Expected row or effect |
| --- | --- |
| #1: a plan_critic run (`a…a`, job `j1a`, outcome `escalate`) at T, and a plan_critic/`escalate` move in `j1a` with summary "It asks: keep or cut?" | stage's own question, after |
| #1: a plan_critic run (`b…b`, job `j1b`, outcome `escalate`) at T, and a plan_critic/`escalate` move in `j1b` with the `RoundsOut` summary (same stage, actor and outcome) | loop ran out, before |
| #2: a refiner run (`c…c`, job `j2`, outcome `escalate`) at T, and a refiner/`escalate` move in `j2` without a summary | undecided, unknown (sha in neither list) |
| #3: a plan_critic run (`a…a`, job `j3`) at T, and a plan_critic/`approve` move in `j3` with summary "The plan critic asked a question it can't settle alone." | required-by-rule, after |
| #4: a ux_designer run (`a…a`, job `j4`) at T, and a ux_designer/`done` move in `j4` | required-by-rule, after |
| #4: a `status_repair`/`system`/`status_restored` move at T | status repair, `not tied to a run`, unknown |
| #4: a `merge_gate`/`system`/`attention` event at T, no `to_status` | no row |
| #5: a `deploy`/`system`/`rollback_failed` move at T with `job_id` `j5`, which has no run; #5 has no run at all | system stop, `not tied to a run`; counted in `Against`, not in questions |
| #6: a `developer` event with outcome `crashed` and no model at T, and a `developer`/`system`/`checks_failed` move | #6 active; system stop, `not tied to a run` |
| #7: an `issue_chat` event with a model at T, and a refiner/`escalate` move with summary "It asks: scope?" | #7 not active (a chat is not a run): stage's own question, counted in `Against`, not in questions |
| #8: a refiner run (`a…a`, job `j8`, `escalate`) and its move in `j8` ("It asks: a?"), both at lo | inside: stage's own question, after |
| #9: a refiner run and move, both at lo − 1 tick | outside |
| #10: a refiner run (`a…a`) at lo + 1 tick | #10 active, no move |
| #11: a refiner run and move, both at now | outside |
| #12: a refiner run (`a…a`, job `j12`) and a refiner/`escalate` move by actor `human` in `j12`, both at now − 1 tick | inside, `unclassified`, after |
| #13: two plan_critic runs in job `j13` at T, shas `a…a` and `b…b`, and a plan_critic/`escalate` move in `j13` with summary "It asks: order?" | stage's own question, `several: a…a,b…b`, unknown |
| #16: a refiner run at now + 1 tick | outside |
| #17: a plan_critic run (`b…b`, job `j17`, outcome `escalate`) at T, its plan_critic/`escalate` move in `j17` with the `RoundsOut` summary, and a plan_critic run with a model but no `issue` (`a…a`, job `j17`) at T | loop ran out, `b…b`, before (not `several: …`): adds nothing to the loop-ran-out-after or could-be-either counts |
| #18: a plan_critic/`escalate` move in `j18` at T with the `RoundsOut` summary, no run on #18, and a plan_critic run with a model but no `issue` (`a…a`, job `j18`) at T | loop ran out, `not tied to a run`, unknown: counted once in could be either, never as after; not active |
| #19: a refiner run (`a…a`, job `j19`, `escalate`) at lo − 1 day, and its refiner/`escalate` move in `j19` at T ("It asks: z?") | `a…a`, after: a run before the window still gives provenance; #19 not active, so in count, not in questions |
| #20: a refiner/`escalate` move in `j20` at T ("It asks: w?"), and a refiner run (`a…a`, job `j20`) logged on #10 at T | `not tied to a run`, unknown: a run on another issue never gives a sha; #20 not active |
| #1 again: a plan_critic run with `repo` `DanielDziubecki/other`, issue 1, job `j1b`, sha `a…a`, at T | #1's `j1b` row stays `b…b`, before; active, asked, questions and count unchanged |
| a move on #14 without `ts`; the line `not json at all`; the line `[1,2]`; a line of 100 000 `[` then 100 000 `]` | skipped lines: 4 |
| a refiner/`escalate` move at T without `issue` | left out |
| #15: a `tick`/`waits` event with a model at T | left out (not a run) |

It printed: active 10 (#1, 2, 3, 4, 6, 8, 10, 12, 13, 17), asked 9 (all but #10: 90%), questions
11, count 16 (the extra five are #5, #7, #18, #19 and #20), the `NOT VERIFIED` line,
`skipped lines: 4`, the totals "required-by-rule 2, loop ran out 3, stage's own question 6, system
stop 2, status repair 1, undecided 1, unclassified 1" and "before 2, after 6, unknown 8", then
"plan_critic runs in the window that answered with post-ADR-086 provenance: 3; loop-ran-out
plan_critic moves after ADR-086: 0; plan_critic escalations that could be either: 1" (#18) and
"recurrence after ADR-086: undetermined (the window is not #149's)".

The previous revision of this command, which looked a move's run up by `job_id` alone among all
events, printed on the same log: #17 and #1's `j1b` `several: a…a,b…b`, #18 and #20 `a…a`, after,
totals "before 0, after 8, unknown 8", and "loop-ran-out plan_critic moves after ADR-086: 1;
… could be either: 2". So the log catches a run index that reads records without an issue, of
another issue or of another repo. Every other log above printed the same with both revisions.

## Findings

From the 12 events #149 quotes, and nothing else:

- **Plan approvals (required-by-rule): 2.** The plan_critic approves on job-radar#57 at 20:50 and
  21:29. transitions.yml always sends an approved plan to needs-human to wait for Daniel's
  `/approve`. They are decisions only Daniel makes, yet `needs_you` counts them like escalations.
- **Escalations: 10.**
  - **9 loop ran out, avoidable** under the rule above: plan_critic on job-radar#57, 14:49 to
    20:29, each after round 2 of 2 of `loops.plan_rounds`. This is the failure ADR-086 addressed.
  - **1 stage's own question, undecided from the record**: idea_planner on job-radar#58 asks
    whether to wait for #57 to merge, a question about dependency order. This document doesn't
    judge whether planning on an unmerged plan should be allowed.
- **Whether loop-ran-out plan_critic escalations recurred after ADR-086** is **not available
  until the command runs**. All nine quoted ones are before the merge of #147 by the clock, but the
  clock doesn't say what the VPS ran, and a window with no plan_critic run of *after* provenance
  can't show that the loops stopped.

Totals over the whole window, from the command (empty until it runs):

| Kind | Moves | Before ADR-086 | After | Unknown |
| --- | --- | --- | --- | --- |
| required-by-rule | | | | |
| loop ran out | | | | |
| stage's own question | | | | |
| system stop | | | | |
| status repair | | | | |
| undecided | | | | |
| unclassified | | | | |
| **all (the finding's Count)** | | | | |

Also from the command: active issues, asked issues, Window's moves on active issues, whether the
window verified, and the recurrence line.

## Follow-ups

Proposals for Daniel, not work done in this ticket:

- **Count required-by-rule moves separately from `needs_you`.** A plan approval and a finished
  design go to needs-human by rule, so `needs_you` counts a required `/approve` wait the same as an
  escalation, and the judge can't tell them apart. Showing them as their own number, next to
  `needs_you`, would let the metric speak about avoidable stops. This touches `Metrics` and
  friction.yml's limits, which are a brake, so it is Daniel's decision, as a separate ticket after
  this spike's numbers are in.

This document proposes no change to the 40% threshold, to `loops.plan_rounds`, or to excluding any
move from `needs_you`.
