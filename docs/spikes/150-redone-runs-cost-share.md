# Spike #150: which redone runs made up 75% of the cost

The judge filed `metric:reruns:DanielDziubecki/ai-factory` (#150). In the 7 days up to
2026-12-19 05:17 UTC, redone runs were 61% of the runs (38 of 62) and 75% of the cost. That is above
friction.yml `detectors.metrics` `redone_cost_above: 0.6`. The metric puts review rounds, critic
rounds, Daniel's answers and retries after a failure into one number, and #150's 12 evidence lines
don't say which of these drove the cost. This document does four things. It says how the code on
`main` turns an event into a redone run and gives it a cause. It gives a read-only command that
rebuilds the judge's snapshot on the VPS, checks it against #150 and only then splits the redone
runs by stage and cause. It names the code on `main` for the two causes #150 quotes. And it says
what the log can and cannot establish.

The developer who wrote this could not read the VPS's `events.jsonl`, so every value that only the
VPS holds is written **not available to the developer**, next to the command that prints it. No
number here is estimated.

This spike changed no prompt, budget, threshold, detector or code. The only file it adds is this one.

## How a run becomes a redone run, and gets its cause

All of it is in `src/Factory.Core/Ui/Metrics.cs` (`Window`, `Reruns`, `Redone`, `CauseOf`, `IsRun`,
`Against`, `Failures`) and `src/Factory.Core/Friction/Detectors.cs` (`Find`, `MetricLimits`,
`Ordered`), and it runs in this order.

**(a) Which events.** `Detectors.Find` drops the tick's journaled waits (`EventReader.IsWait`:
`stage` `tick` and `outcome` `waits`) and every event with `stage` `judge` (`Detectors.JudgeStage`).
It passes the whole remaining log as `all`, not the 7-day window. `MetricLimits` keeps the events
whose `issue` is an integer above 0 and whose `repo` is not empty. It groups them by `repo`. For
each repo it sorts the **full history** with `OrderBy(e => Spend.Ts(e))`, a stable sort: ties keep
log order, and events without a `ts` (`null`) come first. It then calls
`Metrics.Window(events, [], from, now)` with `from = now − window_days` (7, friction.yml).
`Metrics.Window` groups those events per issue (`repo#issue`). Each issue's list keeps the sorted
order.

**(b) What a stage run is** (`Metrics.IsRun`, in code order):
1. no `stage`: not a run;
2. a chat stage: not a run, whatever else it carries. `IssueChat.IsChat` (`src/Factory.Core/Chat/ChatContext.cs`) is
   `issue_chat`, `idea_chat`, or an inbox stage by `Inbox.IsInbox` (`src/Factory.Core/Chat/Inbox.cs`:
   `inbox_brief`, `inbox_chat`). A crashed `inbox_brief` event is not a run either;
3. otherwise a run when its `model` is a `JsonValue`: a string, number or boolean. A `model` that is
   an object, an array or JSON `null` doesn't make a run. It is also a run when its `outcome` is `crashed`
   (`Tick.Crashed`).

`Detectors`' own private `IsRun` (model set, `actor` equal to `stage`, not `budget_exceeded`) is a
different rule. It is used by the cost-outlier and breaker detectors, not by this metric.

**(c) Which runs are redone.** For each issue, in order, `Redone` keeps a set of the stages that have
already run. The second and every later run of a stage is redone. `Reruns` and `Against` count only
the redone runs whose `ts` is in **[now − 7 days, now)** (`Metrics.Window`'s `In`: `t >= from && t < to`,
so a run at exactly `from` counts and one at `now` does not). The events before the window still
count as earlier runs and as causes: an in-window run whose stage first ran before the window is
redone, and a cause set before the window can name it.

**(d) The cause.** `Redone` keeps one `last` cause per issue. A redone run takes `last`, or `other`
when nothing has set it yet. For each event:
- a **run**: when its stage ran before, it is yielded first, with the cause as it stands. Then, if its
  `outcome` is a failure (`Metrics.Failures`: `crashed`, `needs_human` = `Tick.FailedRun`,
  `no_output` = `IssueStage.NoOutputOutcome`), it sets `last` to `a failed run`. A failed redone
  run is therefore named by what came *before* it, and only the runs after it get `a failed run`.
  A successful run leaves `last` as it was;
- **any other event**: `CauseOf` runs, and only for these events. When it gives a cause, that becomes
  `last`; when it gives none, `last` stays (`last = CauseOf(e) ?? last`).

Nothing ever clears a cause. It carries over to every later rerun on the issue, of *any* stage,
until another cause comes. Two examples: a reviewer's `changes` still names a developer rerun after
a successful developer run in between, and a crash of one stage names the next rerun of another.

**(e) The shares.** `Reruns` sums each cause's `cost_usd` (`Metrics.Cost`: 0 when it is missing or not a
number) and `duration_ms` (counted only when the event has a model), then rounds each cause's cost
to 4 decimals (`Math.Round(…, 4)`) and its hours to 2. `Window` adds those rounded costs and divides
by the **unrounded** sum of `cost_usd` over all the window's runs. That is the cost share. The run
share is redone runs over runs. Both are shown with `ToString("0%")` (61%, 75%). The `Share` field
the judge compares with the limit is the cost share rounded to 4 decimals, and the issue title
shows it with `0%` too. `Detectors.MetricLimits` checks it only when `Sample` (the number of runs,
62) is at least `min_sample` (10).

**(f) What is not a redone run.** The ADR-085 fallback (`StageRunner.RunAsync`: on a throttled
provider error with a `fallback` in models.yml, it selects the fallback and, when that model is
listed in the sandbox, `attempt--; continue`) stays *inside* one run and writes one event with
`fallback_from`. It is never a second run. The no-output retry
(`IssueStage.RetryOnce`) writes a `no_output_retry` event, which is not a run (no model) but is a
cause. The run that follows it is a redone run.

**The evidence.** `Metrics.Against(events, "reruns", from, now)` gives the redone runs in `Redone`'s order:
issue by issue, in the order each issue first appears in the sorted history, each issue's runs in
time order. `Detectors.Ordered` then sorts them by `ts`, again stably, and `FrictionIssues.Body`
prints the last `evidence_max` (12) with `TakeLast`. So #150 shows 12 of the 38 ids. The other 26
are not published anywhere outside `events.jsonl`.

## The causes, in three logged groups

These are every string `CauseOf` and `Redone` produce:

| Cause | Set by | Logged group |
| --- | --- | --- |
| `review asked for changes` | a non-run event with `stage` `reviewer`, `outcome` `changes` | after a decision |
| `spec critic asked for changes` | a non-run event with `stage` `spec_critic`, `outcome` `changes` | after a decision |
| `plan critic asked for changes` | a non-run event with `stage` `plan_critic`, `outcome` `changes` | after a decision |
| `your answer` | any non-run event with `stage` `command` (`factory command`), whatever its outcome. `CauseOf` checks `stage` `command` before the failure outcomes, so a `command` event with `outcome` `needs_human` or `no_output` still sets `your answer`, not `a failed run` | after a decision |
| `a failed run` | a run whose `outcome` is `crashed`, `needs_human` or `no_output`, set after that run is counted; or a non-run event (other than `stage` `command`) with one of those outcomes, or `no_output_retry` (`IssueStage.NoOutputRetryOutcome`) | after a failure |
| `other` | nothing has set a cause on the issue yet | unattributed |

The groups are **attributions from the log, not proof** that a run was or wasn't avoidable. A review
round is the process working as designed, yet it may follow a weak first draft. `a failed run` may
have carried over from an unrelated failure of another stage. `other` says only that nothing named
it.

## The command that fills it in

Run it on the VPS. It needs only `python3` (checked with 3.12) and the standard library, and it runs
with `python3 -I`. It opens `~/.local/state/factory/events.jsonl` for reading only, and has no
subprocess, socket, network or file-write call. Every value it matches on is written into it from
#150 by hand, never read from issue text at run time: the repo and issue number, the fingerprint
and count, the published minute (`2026-12-19 05:17` UTC), the 62 runs and 38 redone runs, the 61%
and 75%, and the 12 evidence ids in #150's order.

Its checks, in order. The first that fails stops the command with a line starting
`the historical snapshot could not be verified:` and prints no table.

0. **Reading the log.** `EventReader.All` skips blank lines and lines `JsonNode.Parse` rejects. The
   command skips the same: invalid JSON syntax, and the `NaN` / `Infinity` constants that
   System.Text.Json rejects. A line that is valid JSON but goes past one of Python's decoder limits
   (an integer of more than 4,300 digits) is a record the judge keeps and the command can't read, so
   it stops, naming the line: `line 87 could not be decoded safely (…)`. It can't know that line's
   repo, so this stops it for any repo, which is stricter than the judge. The rule follows the first
   error Python reports on a line: a line whose huge integer comes before a syntax error stops,
   though the judge would skip it. The line is not parsed a second time.

1. **The judge event.** `FrictionIssues.Event` writes one event per issue the judge opens or updates,
   with the judge's `now` as `ts`: `stage` `judge`, `repo` and `issue` of #150, outcome
   `friction_opened` or `friction_updated`, and `reason` `metric:reruns:DanielDziubecki/ai-factory count 38`.
   The command needs exactly one such event with a `ts` in the published minute. A later update
   with another count, or the same count at another minute, doesn't match.
2. **Timestamps at full precision.** `Spend.Ts` reads `ts` as a `DateTimeOffset` (100 ns ticks). The
   command parses `ts` into integer UTC ticks with spike #112's parser (0 to 7 fractional digits,
   `Z` or `±hh:mm` up to ±14:00, inside `DateTimeOffset`'s range). It checks **every** event whose
   `repo` is `DanielDziubecki/ai-factory`, *before* any filter: judge-stage events, tick waits and
   events without a positive `issue` included. If any of them has a present, non-null `ts` this
   parser rejects, the command stops. Where `Spend.Ts` would place it in the order (first, as `null`,
   or somewhere else) is not something to guess. A malformed `ts` on a record the replay would drop
   anyway also stops it, because a log with such a line is not one the replay can vouch for. This is
   stricter than the judge, which would skip such a record without a word. An event with no `ts`, or
   with `"ts": null`, sorts first, as `null` does.
3. **The aggregates.** The command rebuilds [now − 7 d, now) with (a) to (e) above and needs 62 runs,
   38 redone runs, a run share shown as `61%`, and a cost share shown as `75%` both unrounded and
   after rounding to 4 decimals. "Shown" copies .NET's `ToString("0%")`: take the number's
   15-significant-digit form, multiply by 100 and round half away from zero (#112's rule), with
   enough decimal precision for any finite double, so even a ratio near 1e308 is shown and reported
   as a mismatch rather than raising (NaN and infinities are shown as .NET shows them). The
   4-decimal rounding copies `Math.Round`, half to even (a value of 1e16 or more is returned as it is,
   as .NET does, instead of overflowing when scaled). The sums add left to right, as
   `Enumerable.Sum` does. Python 3.12's `sum()` compensates, so the command doesn't use it.
   Before the shares, every run's `cost_usd` must be a finite double. `TryGetValue<double>` reads a
   JSON number past double's range (`1e400`) as Infinity, and the judge's shares become NaN. The
   command stops on such a run, naming its id and line, and also when the finite costs add up past
   double's range. A large but finite cost (`1e308`) goes on to the share check, which stops
   on it.
4. **The evidence.** The last 12 redone runs in `Against`-then-`Ordered` order must be #150's 12 ids,
   in order. The first mismatch is named, for example
   `evidence id 8 is 01a28abc-…, #150 shows 01a28ab6-…`. On a tie in `ts` the order is
   `Against`'s: the issue that first appears in the sorted history comes first, whatever the log
   order of the two runs. The sort key is the `ts` alone, so Python's stable sort keeps that order.

A `verified` line means only that the replay matched #150's aggregates and its 12 published ids.
The other 26 redone runs, and the cause the replay gives each of the 38, were **not independently
verified**: #150 publishes neither. The command says so on the line after `verified`.

It then prints:
- **one table** of runs, `cost_usd` and hours per (stage, cause), grouped `after a decision`,
  `after a failure` and `unattributed`, each group with a subtotal and its share of the window's
  cost. The costs here are unrounded sums per row, so the three subtotals can differ from
  `Reruns`' rounded ones in the 4th decimal;
- **every redone run named `a failed run`**, split by the failure event that last set that cause:
  `crashed` with its error on one line, `needs_human throttled` (`Tick.IsThrottledError` on its
  error: `status 429`, or `rate limit` / `usage limit` in any case), `needs_human other`,
  `no_output`, or `no_output_retry`. Each row gives the rerun's id, issue, stage and `cost_usd`;
  the failure event's id and stage; the minutes and the number of the issue's events between the two,
  counted in the issue's **whole** logged history of the repo: the tick waits and judge-stage events
  the replay drops are counted too, since they were logged in between;
  the failure event's `factory_sha`; and the rerun's `started_by`, `factory_sha` and `fallback_from`
  (`-` when absent).

```bash
python3 -I - ~/.local/state/factory/events.jsonl <<'PY'
import json, math, re, sys
from datetime import datetime
from decimal import Decimal, ROUND_HALF_UP, localcontext

# what #150 states, written in by hand (never read from issue text)
REPO, ISSUE = "DanielDziubecki/ai-factory", 150
FINGERPRINT, COUNT = "metric:reruns:DanielDziubecki/ai-factory", 38
PUBLISHED_MINUTE = "2026-12-19 05:17"     # "as of ... UTC" in #150's body
RUNS, REDONE, RUN_SHARE, COST_SHARE = 62, 38, "61%", "75%"
EVIDENCE = [   # #150's 12 evidence ids, newest last (FrictionIssues.Body: TakeLast(evidence_max))
    "01a28a41-6430-794c-9271-b702724b501c", "01a28a6a-abfd-7b5a-82b1-87d3fc7f28fb",
    "01a28a73-42ca-7b4c-8d5e-d42dc99ff347", "01a28a74-2d4d-7b7b-9bab-56487ac6619a",
    "01a28a76-f610-7e42-9dbf-9449bbb45e22", "01a28a94-008d-784e-9aa7-99e003044d2e",
    "01a28ab2-5f9a-70a2-acbd-d20e4726571b", "01a28ab6-2871-715d-9b4c-fcbeacf973db",
    "01a28abc-129b-736e-9698-ebc25f4e863a", "01a28abf-f618-7251-acec-1c64f5f1b58a",
    "01a28ac5-18f7-7763-877b-2908bdef5eaa", "01a28ae2-a42b-79ce-9398-0644ea982a6f"]
WINDOW_DAYS = 7                                                        # friction.yml window_days
FAILURES = ("crashed", "needs_human", "no_output")                     # Metrics.Failures
CHATS = ("issue_chat", "idea_chat", "inbox_brief", "inbox_chat")       # IssueChat.IsChat, Inbox.IsInbox
GROUPS = {"review asked for changes": "after a decision", "spec critic asked for changes": "after a decision",
          "plan critic asked for changes": "after a decision", "your answer": "after a decision",
          "a failed run": "after a failure", "other": "unattributed"}

# ts as whole UTC 100 ns ticks, as in spike #112: 0 to 7 fractional digits and Z or +-hh:mm; else None
TICKS_PER_SECOND, TICKS_PER_DAY = 10_000_000, 86_400 * 10_000_000
MAX_TICKS = 3_652_059 * TICKS_PER_DAY - 1
TS = re.compile(r"(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2}):(\d{2})(?:\.(\d{1,7}))?(Z|[+-]\d{2}:\d{2})", re.ASCII)

def ticks(s):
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

def utc(t, digits=7):
    day, rest = divmod(t, TICKS_PER_DAY)
    sec, frac = divmod(rest, TICKS_PER_SECOND)
    date = datetime.fromordinal(day + 1).strftime("%Y-%m-%d")
    if digits is None:
        return f"{date} {sec // 3600:02d}:{sec % 3600 // 60:02d}"
    return f"{date}T{sec // 3600:02d}:{sec % 3600 // 60:02d}:{sec % 60:02d}.{frac:07d}Z"

def stop(why):
    sys.exit("the historical snapshot could not be verified: " + why)

def text(v):   # JsonNode?.ToString(): a string as is, other values as JSON
    return None if v is None else v if isinstance(v, str) else json.dumps(v)

def number(v):
    return isinstance(v, (int, float)) and not isinstance(v, bool)

def issue_of(e):   # TryGetValue<int>: an integral JSON number in int32
    v = e.get("issue")
    return v if isinstance(v, int) and not isinstance(v, bool) and -2**31 <= v < 2**31 else None

def has_model(e):  # e["model"] is JsonValue: a non-null string, number or boolean
    return e.get("model") is not None and not isinstance(e.get("model"), (dict, list))

def cost(e):       # Metrics.Cost: TryGetValue<double> reads a number past double's range as +-Infinity
    v = e.get("cost_usd")
    if not number(v):
        return 0.0
    try:
        return float(v)
    except OverflowError:
        return float("inf") if v > 0 else float("-inf")

def ms(e):         # Metrics.Ms
    d = e.get("duration_ms")
    return d if has_model(e) and isinstance(d, int) and not isinstance(d, bool) and -2**63 <= d < 2**63 else 0

def is_run(e):     # Metrics.IsRun: no stage or a chat stage first, then a model or a crash
    stage = text(e.get("stage"))
    if stage is None or stage in CHATS:
        return False
    return has_model(e) or text(e.get("outcome")) == "crashed"

def cause_of(e):   # Metrics.CauseOf, for an event that is not a run
    stage, outcome = text(e.get("stage")), text(e.get("outcome"))
    if outcome == "changes" and stage in ("reviewer", "spec_critic", "plan_critic"):
        return {"reviewer": "review", "spec_critic": "spec critic", "plan_critic": "plan critic"}[stage] + " asked for changes"
    if stage == "command":
        return "your answer"
    if outcome in FAILURES or outcome == "no_output_retry":
        return "a failed run"
    return None

def total(xs):     # Enumerable.Sum: left to right from 0 (Python 3.12's sum() compensates, so not sum())
    t = 0.0
    for x in xs:
        t += x
    return t

def round4(x):     # .NET Math.Round(x, 4): below 1e16 scale, round half to even, scale back; else as is
    return round(x * 10000.0) / 10000.0 if abs(x) < 1e16 else x

def shown(x):      # .NET x.ToString("0%"): 15 significant digits, x 100, half away from zero
    if not math.isfinite(x):   # .NET shows NaN and the infinity symbols, never a number
        return "NaN" if x != x else "Infinity" if x > 0 else "-Infinity"
    with localcontext() as c:  # room for every finite double's integer digits (up to 309, x 100)
        c.prec = 400
        return str(Decimal(f"{x:.15g}").scaleb(2).quantize(Decimal(1), rounding=ROUND_HALF_UP)) + "%"

def one_line(s, n=120):
    s = "".join(" " if c < " " or "\x7f" <= c <= "\x9f" else c for c in str(s)).strip()
    return s if len(s) <= n else s[:n - 1] + "…"

class Constant(Exception):   # not a ValueError, so it can't be mistaken for a decoder limit
    pass

def no_constant(c):   # System.Text.Json rejects NaN and Infinity: the line is skipped
    raise Constant(c)

LINE, TSK = "\0line", "\0ts"   # the line number and the parsed ts, kept beside the event
events = []
# EventReader.All skips blank lines and lines JsonNode.Parse rejects. The first error json.loads reports
# decides: invalid syntax (JSONDecodeError) and NaN/Infinity (Constant) are skipped as the judge skips
# them; any other ValueError is a decoder limit on valid JSON (Python's 4,300-digit integer limit),
# a record the judge keeps and this replay can't read, so it stops.
with open(sys.argv[1], encoding="utf-8") as f:
    for number_, line in enumerate(f, 1):
        if not line.strip():
            continue
        try:
            e = json.loads(line, parse_constant=no_constant)
        except (json.JSONDecodeError, Constant):
            continue
        except ValueError as x:
            stop(f"line {number_} could not be decoded safely ({one_line(x, 80)}), so the record is unknown")
        if isinstance(e, dict):
            e[LINE] = number_
            events.append(e)

# 1. the judge event that wrote the body #150 shows (FrictionIssues.Event: its ts is the judge's `now`)
judge = [e for e in events if text(e.get("stage")) == "judge" and text(e.get("repo")) == REPO and issue_of(e) == ISSUE
         and text(e.get("outcome")) in ("friction_opened", "friction_updated")
         and text(e.get("reason")) == f"{FINGERPRINT} count {COUNT}"
         and ticks(e.get("ts")) is not None and utc(ticks(e.get("ts")), None) == PUBLISHED_MINUTE]
if len(judge) != 1:
    stop(f"{len(judge)} judge events match {REPO}#{ISSUE}, '{FINGERPRINT} count {COUNT}' at {PUBLISHED_MINUTE} UTC (need exactly 1)")
now = ticks(judge[0]["ts"])
start = now - WINDOW_DAYS * TICKS_PER_DAY
print(f"judge event {text(judge[0].get('id'))} ({text(judge[0].get('outcome'))}); window [{utc(start)}, {utc(now)})")

# 2. every event of the repo, before any filter: a ts that is present and not null must parse
for e in events:
    if text(e.get("repo")) != REPO:
        continue
    e[TSK] = None if e.get("ts") is None else ticks(e.get("ts"))
    if e.get("ts") is not None and e[TSK] is None:
        stop(f"the ts of event {text(e.get('id'))} (line {e[LINE]}) doesn't parse, so its place in Spend.Ts's order is unknown")

# 3. the repo's history as Detectors.Find and MetricLimits give it to Metrics.Window
mine = [e for e in events
        if text(e.get("repo")) == REPO
        and not (text(e.get("stage")) == "tick" and text(e.get("outcome")) == "waits")   # EventReader.IsWait
        and text(e.get("stage")) != "judge"                                              # Detectors.JudgeStage
        and (issue_of(e) or 0) > 0]
mine.sort(key=lambda e: (0, 0) if e[TSK] is None else (1, e[TSK]))   # a stable OrderBy(Spend.Ts): no ts first
def inside(e):
    return e[TSK] is not None and start <= e[TSK] < now
issues = {}
for e in mine:
    issues.setdefault(issue_of(e), []).append(e)

def redone():   # Metrics.Redone, with the event that last set the cause
    for issue, rows in issues.items():
        seen, last, by = set(), None, None
        for i, e in enumerate(rows):
            if is_run(e):
                stage = text(e.get("stage")) or ""
                if stage in seen:
                    yield e, last or "other", by, rows, i
                seen.add(stage)
                if text(e.get("outcome")) in FAILURES:
                    last, by = "a failed run", i
                continue
            c = cause_of(e)
            if c is not None:
                last, by = c, i

again = [x for x in redone() if inside(x[0])]
runs = [e for e in mine if inside(e) and is_run(e)]
per = {}
for e, c, *_ in again:   # Metrics.Reruns
    per[c] = per.get(c, 0.0) + cost(e)
for e in runs:   # a cost .NET reads as +-Infinity makes the shares NaN: nothing to compare
    if not math.isfinite(cost(e)):
        stop(f"the cost_usd of run {text(e.get('id'))} (line {e[LINE]}) is {json.dumps(e.get('cost_usd'))[:40]}, which is not a finite double")
rounded = sorted(((c, sum(1 for x in again if x[1] == c), round4(v)) for c, v in per.items()),
                 key=lambda r: (-r[2], -r[1], r[0]))
again_cost, all_cost = total(r[2] for r in rounded), total(cost(e) for e in runs)
if not (math.isfinite(again_cost) and math.isfinite(all_cost)):
    stop(f"the costs add up past double's range (redone {again_cost}, all {all_cost})")

# 4. the checks, first mismatch wins
if len(runs) != RUNS:
    stop(f"the window holds {len(runs)} runs, #150 shows {RUNS}")
if len(again) != REDONE:
    stop(f"the window holds {len(again)} redone runs, #150 shows {REDONE}")
if shown(len(again) / len(runs)) != RUN_SHARE:
    stop(f"the run share shows as {shown(len(again) / len(runs))}, #150 shows {RUN_SHARE}")
if all_cost <= 0 or shown(again_cost / all_cost) != COST_SHARE:
    stop(f"the cost share shows as {'-' if all_cost <= 0 else shown(again_cost / all_cost)}, #150 shows {COST_SHARE}")
if shown(round4(again_cost / all_cost)) != COST_SHARE:
    stop(f"the cost share rounded to 4 decimals shows as {shown(round4(again_cost / all_cost))}, #150 shows {COST_SHARE}")
order = [x[0] for x in sorted(again, key=lambda x: x[0][TSK])]   # Metrics.Against, then Detectors.Ordered
replayed = [text(e.get("id")) for e in order[-len(EVIDENCE):]]
for n, (got, want) in enumerate(zip(replayed, EVIDENCE), 1):
    if got != want:
        stop(f"evidence id {n} is {got}, #150 shows {want}")
print(f"verified: {len(runs)} runs, {len(again)} redone ({RUN_SHARE}), {COST_SHARE} of cost "
      f"(unrounded {again_cost / all_cost!r}, rounded {round4(again_cost / all_cost)!r}), the 12 evidence ids in order")
print(f"only the aggregates and the last {len(EVIDENCE)} ids are checked: the other {len(again) - len(EVIDENCE)} redone runs and every attribution are this replay's")

# 5. the table
print("group | stage | cause | runs | cost_usd | hours")
for group in ("after a decision", "after a failure", "unattributed"):
    mine_ = [x for x in again if GROUPS[x[1]] == group]
    for stage, c in sorted({(text(x[0].get("stage")), x[1]) for x in mine_}):
        xs = [x[0] for x in mine_ if (text(x[0].get("stage")), x[1]) == (stage, c)]
        print(f"{group} | {stage} | {c} | {len(xs)} | {total(map(cost, xs)):.6f} | {total(ms(e) for e in xs) / 3_600_000:.2f}")
    g = total(cost(x[0]) for x in mine_)
    print(f"{group} | subtotal | - | {len(mine_)} | {g:.6f} | {total(ms(x[0]) for x in mine_) / 3_600_000:.2f} | {g / all_cost:.1%} of the window's {all_cost:.6f}")

# 6. 'a failed run': the failure event that last set the cause
print("a failed run: rerun | issue | stage | cost_usd | set by | its stage | kind | minutes after | events between | its factory_sha | started_by | factory_sha | fallback_from")
# events between are counted in the issue's whole logged history, the waits and judge events the replay drops included
whole = sorted((e for e in events if text(e.get("repo")) == REPO and (issue_of(e) or 0) > 0),
               key=lambda e: (0, 0) if e[TSK] is None else (1, e[TSK]))
place, counts = {}, {}   # each event's position in its issue's whole history
for e in whole:
    place[id(e)] = counts[issue_of(e)] = counts.get(issue_of(e), -1) + 1
for e, c, by, rows, i in sorted((x for x in again if x[1] == "a failed run"), key=lambda x: x[0][TSK]):
    f = rows[by]
    between = place[id(e)] - place[id(f)] - 1
    outcome, error = text(f.get("outcome")), text(f.get("error"))
    if outcome == "crashed":
        kind = "crashed: " + one_line(error or "")
    elif outcome == "needs_human":
        up = None if error is None else "".join(c.upper() if len(c.upper()) == 1 else c for c in error)   # OrdinalIgnoreCase, per char
        throttled = error is not None and ("status 429" in error or "RATE LIMIT" in up or "USAGE LIMIT" in up)   # Tick.IsThrottledError
        kind = "needs_human throttled" if throttled else "needs_human other"
    else:
        kind = outcome
    minutes = "?" if f[TSK] is None else f"{(e[TSK] - f[TSK]) / (60 * TICKS_PER_SECOND):.1f}"
    print(f"{text(e.get('id'))} | {REPO}#{issue_of(e)} | {text(e.get('stage'))} | {cost(e):.6f} | {text(f.get('id'))} | "
          f"{text(f.get('stage'))} | {kind} | {minutes} | {between} | {text(f.get('factory_sha')) or '-'} | {text(e.get('started_by')) or '-'} | "
          f"{text(e.get('factory_sha')) or '-'} | {text(e.get('fallback_from')) or '-'}")
PY
```

### The two quoted events

This lookup is read-only too, and it prints only the listed fields. For each of #150's two quoted
ids, it prints the event and the next event of the same repo, issue and stage that has a `model`,
or says there is none:

```bash
python3 -I - ~/.local/state/factory/events.jsonl <<'PY'
import json, sys

IDS = ["01a28a41-6430-794c-9271-b702724b501c", "01a28a94-008d-784e-9aa7-99e003044d2e"]   # #150's two quoted events
FIELDS = ["id", "ts", "stage", "outcome", "started_by", "family", "model", "fallback_from", "factory_sha"]

def text(v):
    return None if v is None else v if isinstance(v, str) else json.dumps(v)

def show(e):
    error = text(e.get("error"))
    error = None if error is None else "".join(" " if c < " " or "\x7f" <= c <= "\x9f" else c for c in error).strip()[:200]
    return " | ".join(f"{k}={text(e.get(k)) or '-'}" for k in FIELDS) + f" | error={error or '-'}"

events = []
with open(sys.argv[1], encoding="utf-8") as f:
    for line in f:
        try:
            e = json.loads(line)
        except ValueError:
            continue
        if isinstance(e, dict):
            events.append(e)

for wanted in IDS:
    at = [i for i, e in enumerate(events) if text(e.get("id")) == wanted]
    if len(at) != 1:
        print(f"{wanted}: {len(at)} events with this id (need exactly 1)")
        continue
    e = events[at[0]]
    print("event:    " + show(e))
    nxt = next((x for x in events[at[0] + 1:] if x.get("model") is not None and not isinstance(x.get("model"), (dict, list)) and text(x.get("repo")) == text(e.get("repo"))
                and x.get("issue") == e.get("issue") and text(x.get("stage")) == text(e.get("stage"))), None)
    print("next run: " + ("none in the log (missing)" if nxt is None else show(nxt)))
PY
```

| Field | `01a28a41-6430-794c-9271-b702724b501c` | its next model run | `01a28a94-008d-784e-9aa7-99e003044d2e` | its next model run |
| --- | --- | --- | --- | --- |
| ts, stage, outcome | 2026-12-18 17:44, ux_designer, crashed (from #150) | not available to the developer | 2026-12-18 19:14, reviewer, needs_human (from #150) | not available to the developer |
| started_by, family, model, fallback_from, factory_sha | not available to the developer | not available to the developer | not available to the developer | not available to the developer |

### Checked on synthetic logs

The command and the lookup were run with Python 3.12 on synthetic `events.jsonl` files made by the
generator below. It only prints JSON lines. The baseline has these parts:
- 62 runs and 38 redone runs on 21 issues;
- all six causes, with `review asked for changes` left in place over a successful run, and a crashed
  `inbox_brief` event (not a run) that names the next developer rerun on its issue;
- #150's 12 ids on #125, #135 and #146 at #150's times, including the ux_designer crash
  (a run with no cost), the reviewer's `needs_human` usage limit, and a rerun with `fallback_from`;
- a cost share of 0.7457627… (75%);
- the judge event at `2026-12-19T05:17:12.3456784Z`, and one unparsable line.

The same baseline, every variant below that ends in V except `bad-ts-wait-nan`, and `cost-huge` and `cost-infinite`, were also given to the real
`Detectors.Find` (built from `main` in a scratch console project outside the repository). On the
three `bad-ts-…` variants on excluded records, the real judge still files the same finding, where the
replay stops on purpose. On the baseline it produced `Runs that were redone is 75% (above 60%)`,
"61% of runs, 75% of cost on 62 items", the same 12 ids in the same order, and the same per-cause
counts and costs as the replay. Python's `0%` and `Math.Round` copies also agreed with .NET 10 on
the half-way values 0.745, 0.755, 0.605, 0.615, 0.005 and 0.125. The two loader variants,
`bad-ts-wait-huge-int` and `bad-ts-wait-nan`, were checked with Python only, **not in .NET**.

```bash
python3 -I - <<'PY' > baseline.jsonl     # python3 -I - cost-down <<'PY' > cost-down.jsonl makes a variant
import json, sys

REPO = "DanielDziubecki/ai-factory"
variant = sys.argv[1] if len(sys.argv) > 1 else "baseline"
log, n = [], [0]

def put(ts, issue, stage, outcome, **more):
    n[0] += 1
    e = {"id": more.pop("id", f"ev-{n[0]:03d}"), "ts": ts, "repo": more.pop("repo", REPO), "issue": issue,
         "stage": stage, "actor": more.pop("actor", "system"), "outcome": outcome}
    if "ts_" in more:
        e["ts"] = more.pop("ts_")
    e.update(more)
    log.append(e)
    return e

def run(ts, issue, stage, outcome="done", cost=0.25, **more):
    return put(ts, issue, stage, outcome, actor=stage, family="claude-code", model="claude-code/m",
               cost_usd=cost, duration_ms=600_000, **more)

def rerun(ts, issue, stage, outcome="done", cost=0.40, **more):
    return run(ts, issue, stage, outcome, cost, started_by="tick", factory_sha="sha-synthetic", **more)

def verdict(ts, issue, stage, outcome="changes"):
    return put(ts, issue, stage, outcome)

def day(d, h, m=0):
    return f"2026-12-{d:02d}T{h:02d}:{m:02d}:00Z"

FROM, NOW = "2026-12-12T05:17:12.3456784Z", "2026-12-19T05:17:12.3456784Z"

# the 26 earlier redone runs: 18 issues, one first run each
i = 301; run(day(13, 1), i, "developer"); verdict(day(13, 2), i, "reviewer")
big = rerun(day(13, 3), i, "developer", cost=3.20); rerun(day(13, 4), i, "developer")
i = 302; run(day(13, 5), i, "developer"); rerun(day(13, 6), i, "developer"); verdict(day(13, 7), i, "reviewer"); rerun(day(13, 8), i, "developer")
i = 303; run(day(13, 9), i, "refiner"); verdict(day(13, 10), i, "spec_critic"); rerun(day(13, 11), i, "refiner")
i = 304; run(day(13, 12), i, "refiner"); verdict(day(13, 13), i, "spec_critic"); rerun(day(13, 14), i, "refiner")
verdict(day(13, 15), i, "spec_critic"); rerun(day(13, 16), i, "refiner")
i = 305; run(day(14, 1), i, "idea_planner"); verdict(day(14, 2), i, "plan_critic"); rerun(day(14, 3), i, "idea_planner")
i = 306; run(day(14, 4), i, "idea_planner"); verdict(day(14, 5), i, "plan_critic"); rerun(day(14, 6), i, "idea_planner")
put(day(14, 7), i, "command", "answered", actor="human"); rerun(day(14, 8), i, "idea_planner")
i = 307
first307 = run(day(14, 9), i, "refiner"); answer307 = put(day(14, 10), i, "command", "answered", actor="human")
rerun(day(14, 11), i, "refiner")
i = 308; run(day(14, 12), i, "developer"); put(day(14, 13), i, "developer", "no_output", to_status="needs-human")
rerun(day(14, 14), i, "developer")
i = 309; run(day(15, 1), i, "developer")
put(day(15, 2), i, "inbox_brief", "crashed", error="models.yml: role inbox_brief has unknown input 'inbox'")
rerun(day(15, 3), i, "developer")
i = 310; run(day(15, 4), i, "developer"); verdict(day(15, 5), i, "reviewer")
rerun(day(15, 6), i, "developer", "needs_human", error="no valid output after 3 attempts: the answer contains no JSON object")
rerun(day(15, 7), i, "developer")
i = 311; first311 = run(day(15, 8), i, "developer"); rerun(day(15, 9), i, "developer")
i = 312; run(day(15, 10), i, "reviewer"); last312 = rerun(day(15, 11), i, "reviewer")
i = 313; run(day(16, 1), i, "developer"); put(day(16, 2), i, "command", "answered", actor="human")
rerun(day(16, 3), i, "developer"); rerun(day(16, 4), i, "developer")
i = 314; run(day(16, 5), i, "ux_designer"); put(day(16, 6), i, "ux_designer", "no_output_retry")
rerun(day(16, 7), i, "ux_designer")
i = 315; run(day(16, 8), i, "developer"); verdict(day(16, 9), i, "reviewer"); rerun(day(16, 10), i, "developer")
i = 316; run(day(16, 11), i, "refiner"); verdict(day(16, 12), i, "plan_critic"); rerun(day(16, 13), i, "refiner")
i = 317; run(day(17, 1), i, "developer"); rerun(day(17, 2), i, "developer"); rerun(day(17, 3), i, "developer")
i = 318; run(day(17, 4), i, "developer"); verdict(day(17, 5), i, "reviewer"); rerun(day(17, 6), i, "developer")
put(day(17, 7), i, "developer", "labelled"); rerun(day(17, 8), i, "developer")

# the last 12, with #150's ids and times (#125, #135, #146)
run(day(17, 9), 125, "ux_designer"); run(day(17, 10), 125, "developer"); run(day(17, 11), 125, "reviewer")
run(day(17, 12), 135, "developer"); run(day(17, 13), 135, "reviewer"); run(day(17, 14), 146, "refiner")
put(day(18, 17, 0), 125, "command", "answered", actor="human")
put(day(18, 17, 44), 125, "ux_designer", "crashed", id="01a28a41-6430-794c-9271-b702724b501c",
    error="models.yml: role inbox_brief has unknown input 'inbox' (plan, issue, pr, friction, draft)")
rerun(day(18, 18, 29), 135, "developer", id="01a28a6a-abfd-7b5a-82b1-87d3fc7f28fb")
put(day(18, 18, 35), 135, "developer", "no_output_retry")
rerun(day(18, 18, 38), 135, "developer", id="01a28a73-42ca-7b4c-8d5e-d42dc99ff347")
rerun(day(18, 18, 39), 125, "ux_designer", id="01a28a74-2d4d-7b7b-9bab-56487ac6619a")
rerun(day(18, 18, 43), 135, "reviewer", id="01a28a76-f610-7e42-9dbf-9449bbb45e22")
rerun(day(18, 19, 14), 125, "reviewer", "needs_human", id="01a28a94-008d-784e-9aa7-99e003044d2e",
      error="pi's provider stopped with error: Codex error: The usage limit has been reached")
rerun(day(18, 19, 47), 125, "reviewer", id="01a28ab2-5f9a-70a2-acbd-d20e4726571b", fallback_from="openai-codex")
verdict("2026-12-18T19:47:30Z", 125, "reviewer")
e8 = rerun(day(18, 19, 52), 125, "developer", id="01a28ab6-2871-715d-9b4c-fcbeacf973db")
e9 = rerun(day(18, 19, 58), 125, "reviewer", id="01a28abc-129b-736e-9698-ebc25f4e863a")
verdict("2026-12-18T19:58:30Z", 125, "reviewer")
rerun(day(18, 20, 2), 125, "developer", id="01a28abf-f618-7251-acec-1c64f5f1b58a")
rerun(day(18, 20, 8), 125, "reviewer", id="01a28ac5-18f7-7763-877b-2908bdef5eaa")
verdict(day(18, 20, 30), 146, "spec_critic")
rerun(day(18, 20, 40), 146, "refiner", "escalate", id="01a28ae2-a42b-79ce-9398-0644ea982a6f")

judge = {"id": "judge-150", "ts": NOW, "repo": REPO, "issue": 150, "stage": "judge", "actor": "system",
         "outcome": "friction_updated", "reason": "metric:reruns:DanielDziubecki/ai-factory count 38"}
log.append(judge)

compensate = lambda: run(day(17, 15), 319, "developer")   # a new in-window first run, so the totals stay
if variant == "baseline":
    pass
elif variant == "left-out":       # chat and inbox runs, another repo, a later #150 update: each would add runs if admitted
    run(day(16, 22), 125, "issue_chat", "replied", cost=5.0); run(day(16, 23), 125, "issue_chat", "replied", cost=5.0)
    run(day(17, 16), 125, "inbox_brief", cost=5.0); run(day(17, 17), 125, "inbox_brief", cost=5.0)
    run(day(17, 18), 125, "developer", cost=5.0, repo="DanielDziubecki/job-radar")
    log.append(dict(judge, id="judge-150-later", ts="2026-12-19T09:17:00Z"))
elif variant == "judge-left-out":  # two judge-stage events with a model and a cost: two runs and a redone one if admitted
    run(day(16, 20), 317, "judge", cost=5.0); run(day(16, 21), 317, "judge", cost=5.0)
elif variant == "wait-left-out":   # two tick waits with a model and a cost: two runs and a redone one if admitted
    run(day(16, 20), 317, "tick", "waits", cost=5.0); run(day(16, 21), 317, "tick", "waits", cost=5.0)
elif variant == "judge-cause-left-out":   # a judge-stage no_output before #317's 'other' reruns would rename them
    put(day(17, 1, 30), 317, "judge", "no_output")
elif variant == "no-output-supersedes":   # #308: an inbox_brief crash before its no_output; the no_output still names the rerun
    log.append({"id": "crash-308", "ts": "2026-12-14T12:30:00Z", "repo": REPO, "issue": 308, "stage": "inbox_brief",
                "actor": "system", "outcome": "crashed", "error": "synthetic crash"})
elif variant == "retry-supersedes":       # #314: an inbox_brief crash before its no_output_retry
    log.append({"id": "crash-314", "ts": "2026-12-16T05:30:00Z", "repo": REPO, "issue": 314, "stage": "inbox_brief",
                "actor": "system", "outcome": "crashed", "error": "synthetic crash"})
elif variant == "command-failed-outcome": # #307's answer carries a failure outcome: stage command still wins
    answer307["outcome"] = "needs_human"
elif variant == "first-run-before-window":
    first311["ts"] = "2026-12-11T00:00:00Z"; compensate()
elif variant == "first-run-gone":
    log.remove(first311); compensate()
elif variant == "cause-before-window":
    first307["ts"] = "2026-12-11T00:00:00Z"; answer307["ts"] = "2026-12-11T01:00:00Z"; compensate()
elif variant == "cause-gone":
    log.remove(answer307)
elif variant == "run-at-from":
    first311["ts"] = FROM
elif variant == "run-before-from":
    first311["ts"] = "2026-12-12T05:17:12.3456783Z"
elif variant == "rerun-at-now":
    rerun(NOW, 125, "reviewer")
elif variant == "rerun-before-now":
    rerun("2026-12-19T05:17:12.3456783Z", 125, "reviewer")
elif variant == "ids-swapped":
    e8["id"], e9["id"] = e9["id"], e8["id"]
elif variant == "ids-tied":     # #150's 2nd id (#135) at the 1st id's tick (#125) and written before it in the log
    second = next(e for e in log if e["id"] == "01a28a6a-abfd-7b5a-82b1-87d3fc7f28fb")
    log.remove(second); second["ts"] = "2026-12-18T17:44:00Z"
    log.insert(next(k for k, e in enumerate(log) if e["id"] == "01a28a41-6430-794c-9271-b702724b501c"), second)
elif variant == "wait-between":  # #308: a tick wait between its no_output and the rerun it names
    put("2026-12-14T13:30:00Z", 308, "tick", "waits", reason="synthetic wait")
elif variant == "cost-down":
    big["cost_usd"] = 2.0
elif variant == "cost-share-up":     # same counts: unrounded 0.75495… shows 75%, rounded 0.755 shows 76%
    big["cost_usd"] = 4.0848
elif variant == "cost-share-down":   # same counts: unrounded 0.74495… shows 74%, rounded 0.745 shows 75%
    big["cost_usd"] = 3.1248
elif variant == "cost-offsetting":   # finite costs that cancel in the window's total but not in the redone total
    next(e for e in log if e["issue"] == 301)["cost_usd"] = -1e30; big["cost_usd"] = 1e30
elif variant == "cost-huge":     # a finite cost that overflows when scaled by 10^4
    big["cost_usd"] = 1e308
elif variant == "cost-infinite": # a JSON number beyond double's range: .NET reads it as Infinity
    big["cost_usd"] = 10 ** 400
elif variant == "judge-missing":
    log.remove(judge)
elif variant == "judge-doubled":
    log.append(dict(judge, id="judge-150-again", ts="2026-12-19T05:17:40Z"))
elif variant == "redone-removed":
    log.remove(last312)
elif variant == "bad-ts":
    last312["ts"] = "2026-12-15 sometime"
elif variant == "bad-ts-judge-stage":   # an otherwise excluded judge-stage event of the repo
    put(day(16, 20), 125, "judge", "friction_opened", ts_="2026-12-16 sometime")
elif variant == "bad-ts-wait":          # an otherwise excluded tick wait of the repo
    put(day(16, 20), 125, "tick", "waits", ts_="2026-12-16 sometime")
elif variant == "bad-ts-no-issue":      # an otherwise excluded event of the repo with issue 0
    put(day(16, 20), 0, "tick", "done", ts_="2026-12-16 sometime")
elif variant == "bad-ts-wait-huge-int": # bad-ts-wait plus an unused 4,301-digit integer, valid JSON
    put(day(16, 20), 125, "tick", "waits", ts_="2026-12-16 sometime", unused="HUGE-INT")
elif variant == "bad-ts-wait-nan":      # bad-ts-wait plus cost_usd NaN, which System.Text.Json rejects
    put(day(16, 20), 125, "tick", "waits", ts_="2026-12-16 sometime", cost_usd=float("nan"))
else:
    sys.exit("unknown variant " + variant)

for e in log:   # json.dumps can't write 10**4300 in 3.12, so the huge integer goes in as raw text
    print(json.dumps(e).replace('"HUGE-INT"', "1" + "0" * 4300))
print("not json at all")
PY
```

On the baseline the command prints exactly:

```
judge event judge-150 (friction_updated); window [2026-12-12T05:17:12.3456784Z, 2026-12-19T05:17:12.3456784Z)
verified: 62 runs, 38 redone (61%), 75% of cost (unrounded 0.7457627118644072, rounded 0.7458), the 12 evidence ids in order
only the aggregates and the last 12 ids are checked: the other 26 redone runs and every attribution are this replay's
group | stage | cause | runs | cost_usd | hours
after a decision | developer | review asked for changes | 9 | 6.400000 | 1.50
after a decision | developer | your answer | 2 | 0.800000 | 0.33
after a decision | idea_planner | plan critic asked for changes | 2 | 0.800000 | 0.33
after a decision | idea_planner | your answer | 1 | 0.400000 | 0.17
after a decision | refiner | plan critic asked for changes | 1 | 0.400000 | 0.17
after a decision | refiner | spec critic asked for changes | 4 | 1.600000 | 0.67
after a decision | refiner | your answer | 1 | 0.400000 | 0.17
after a decision | reviewer | review asked for changes | 2 | 0.800000 | 0.33
after a decision | ux_designer | your answer | 1 | 0.000000 | 0.00
after a decision | subtotal | - | 23 | 11.600000 | 3.67 | 49.2% of the window's 23.600000
after a failure | developer | a failed run | 4 | 1.600000 | 0.67
after a failure | reviewer | a failed run | 3 | 1.200000 | 0.50
after a failure | ux_designer | a failed run | 2 | 0.800000 | 0.33
after a failure | subtotal | - | 9 | 3.600000 | 1.50 | 15.3% of the window's 23.600000
unattributed | developer | other | 5 | 2.000000 | 0.83
unattributed | reviewer | other | 1 | 0.400000 | 0.17
unattributed | subtotal | - | 6 | 2.400000 | 1.00 | 10.2% of the window's 23.600000
a failed run: rerun | issue | stage | cost_usd | set by | its stage | kind | minutes after | events between | its factory_sha | started_by | factory_sha | fallback_from
ev-030 | DanielDziubecki/ai-factory#308 | developer | 0.400000 | ev-029 | developer | no_output | 60.0 | 0 | - | tick | sha-synthetic | -
ev-033 | DanielDziubecki/ai-factory#309 | developer | 0.400000 | ev-032 | inbox_brief | crashed: models.yml: role inbox_brief has unknown input 'inbox' | 60.0 | 0 | - | tick | sha-synthetic | -
ev-037 | DanielDziubecki/ai-factory#310 | developer | 0.400000 | ev-036 | developer | needs_human other | 60.0 | 0 | sha-synthetic | tick | sha-synthetic | -
ev-048 | DanielDziubecki/ai-factory#314 | ux_designer | 0.400000 | ev-047 | ux_designer | no_output_retry | 60.0 | 0 | - | tick | sha-synthetic | -
01a28a73-42ca-7b4c-8d5e-d42dc99ff347 | DanielDziubecki/ai-factory#135 | developer | 0.400000 | ev-072 | developer | no_output_retry | 3.0 | 0 | - | tick | sha-synthetic | -
01a28a74-2d4d-7b7b-9bab-56487ac6619a | DanielDziubecki/ai-factory#125 | ux_designer | 0.400000 | 01a28a41-6430-794c-9271-b702724b501c | ux_designer | crashed: models.yml: role inbox_brief has unknown input 'inbox' (plan, issue, pr, friction, draft) | 55.0 | 0 | - | tick | sha-synthetic | -
01a28a76-f610-7e42-9dbf-9449bbb45e22 | DanielDziubecki/ai-factory#135 | reviewer | 0.400000 | ev-072 | developer | no_output_retry | 8.0 | 1 | - | tick | sha-synthetic | -
01a28a94-008d-784e-9aa7-99e003044d2e | DanielDziubecki/ai-factory#125 | reviewer | 0.400000 | 01a28a41-6430-794c-9271-b702724b501c | ux_designer | crashed: models.yml: role inbox_brief has unknown input 'inbox' (plan, issue, pr, friction, draft) | 90.0 | 1 | - | tick | sha-synthetic | -
01a28ab2-5f9a-70a2-acbd-d20e4726571b | DanielDziubecki/ai-factory#125 | reviewer | 0.400000 | 01a28a94-008d-784e-9aa7-99e003044d2e | reviewer | needs_human throttled | 33.0 | 0 | sha-synthetic | tick | sha-synthetic | openai-codex
```

Each variant changes the baseline in one way. **V** is the output above, unchanged.

| Variant | Change | Expected | Why |
| --- | --- | --- | --- |
| `left-out` | adds two `issue_chat` and two `inbox_brief` runs on #125 costing $5 each (each with a model), a $5 developer rerun in `DanielDziubecki/job-radar`, and a later count-38 judge event at 09:17 | V | chat and inbox stages are never runs, the other repo is another group, and the later judge event is outside the minute. Admitted, they would add 4 or 5 runs |
| `judge-left-out` | adds two events with `stage` `judge` on #317, each with a `model` and $5 | V | `Detectors.Find` drops them. With that filter removed the replay stops: `the window holds 64 runs, #150 shows 62` (checked) |
| `wait-left-out` | adds two tick waits (`stage` `tick`, `outcome` `waits`) on #317, each with a `model` and $5 | V | `EventReader.IsWait` drops them. With that filter removed the replay stops: `the window holds 64 runs, #150 shows 62` (checked) |
| `judge-cause-left-out` | adds a judge-stage `no_output` event on #317 just before its two `other` developer reruns | V | dropped, so it is no cause. With the judge filter removed, the replay still verifies, but #317's two reruns move from `developer / other` (5 → 3) to `developer / a failed run` (4 → 6), set by that event (checked) |
| `no-output-supersedes` | adds a crashed `inbox_brief` event on #308 at 12:30, before its `no_output` move at 13:00 | V | the later `no_output` replaces the crash: the split still names `ev-029`, `no_output`, for rerun `ev-030`. With `no_output` taken out of the failure outcomes, it names `crash-308`, `crashed` (checked) |
| `retry-supersedes` | adds a crashed `inbox_brief` event on #314 at 05:30, before its `no_output_retry` at 06:00 | V | the split still names `ev-047`, `no_output_retry`, for rerun `ev-048`. Without `no_output_retry` as a cause, it names `crash-314`, `crashed` (checked) |
| `command-failed-outcome` | #307's `command` event gets `outcome` `needs_human` | V | `stage` `command` wins over the failure outcome: the rerun stays `refiner / your answer`. Checking failures first would move it to `refiner / a failed run` (checked) |
| `first-run-before-window` | #311's first developer run moves to 2026-12-11, and a new in-window first run (#319) keeps the totals at 62 | V | the run before the window still makes #311's in-window run redone (`other`) |
| `first-run-gone` | #311's first run is removed and #319 is added | stop: `the window holds 37 redone runs, #150 shows 38` | without an earlier run, #311's run is a first run |
| `cause-before-window` | #307's first refiner run and its `command` event move to 2026-12-11, and #319 is added | V | the cause set before the window still names the in-window rerun `your answer` |
| `cause-gone` | #307's `command` event is removed | verified; the row `refiner / your answer` (1, 0.40) moves to `refiner / other`, and the subtotals become 22 / 11.20 / 47.5% and 7 / 2.80 / 11.9% | the counts and the cost share don't depend on the cause |
| `run-at-from` | #311's first run moves to exactly `from` (`2026-12-12T05:17:12.3456784Z`) | V | `from` is inside: still 62 runs |
| `run-before-from` | the same, one tick earlier (`…12.3456783Z`) | stop: `the window holds 61 runs, #150 shows 62` | it left the window |
| `rerun-at-now` | adds a reviewer rerun on #125 at exactly `now` | V | `now` is outside |
| `rerun-before-now` | the same, one tick earlier | stop: `the window holds 63 runs, #150 shows 62` | it is inside |
| `ids-swapped` | the ids of #150's 8th and 9th evidence runs are swapped (same aggregates) | stop: `evidence id 8 is 01a28abc-129b-736e-9698-ebc25f4e863a, #150 shows 01a28ab6-2871-715d-9b4c-fcbeacf973db` | the order is checked |
| `ids-tied` | #150's 2nd evidence run (#135, `01a28a6a-…`) moves to the 1st one's tick (#125, `01a28a41-…`, 17:44) and is written **before** it in the log | V | #125 appears first in the sorted history, so `Against` puts its run first, as the real judge does (checked). A replay that broke the tie by log order stops: `evidence id 1 is 01a28a6a-abfd-7b5a-82b1-87d3fc7f28fb, #150 shows 01a28a41-6430-794c-9271-b702724b501c` (checked) |
| `wait-between` | adds a tick wait on #308 at 13:30, between its `no_output` (13:00) and rerun `ev-030` (14:00) | V except the `ev-030` row, whose events between become `1` | the wait is not in the metric, so the counts, shares and cause stay; but it was logged in between |
| `cost-down` | the $3.20 rerun on #301 costs $2.00 (same counts) | stop: `the cost share shows as 73%, #150 shows 75%` | a cost alone changes the share |
| `cost-share-up` | the same rerun costs $4.0848 (same counts and ids) | stop: `the cost share rounded to 4 decimals shows as 76%, #150 shows 75%` | unrounded 0.7549500098… shows 75%, so only the 4-decimal check (0.755) stops it. With that check removed the replay prints `verified` (checked) |
| `cost-share-down` | the same rerun costs $3.1248 (same counts and ids) | stop: `the cost share shows as 74%, #150 shows 75%` | rounded to 4 decimals it is 0.745, which shows 75%, so only the unrounded check stops it. With that check removed the replay prints `verified` (checked) |
| `cost-offsetting` | #301's first run costs `-1e30` and its $3.20 rerun `1e30` (finite, same counts) | stop: `the cost share shows as 4962779156327550000000000000000%, #150 shows 75%` | the two cancel in the window's total, adding left to right (the costs added between them are lost against 1e30, which leaves about 20.15), but not in the redone total (1e30), so the ratio is about 5e28. `shown` formats every finite double (Decimal precision 400) and NaN/Infinity, so a large ratio reaches the diagnostic instead of raising. .NET 10's `ToString("0%")` gives the same digits for this ratio (checked) |
| `cost-huge` | the same rerun costs `1e308` (finite) | stop: `the cost share shows as 100%, #150 shows 75%` | the judge shows 100% too (checked); no overflow on the way |
| `cost-infinite` | the same rerun's `cost_usd` is `1` followed by 400 zeros | stop: `the cost_usd of run ev-003 (line 3) is 1000000000000000000000000000000000000000, which is not a finite double` | .NET reads it as Infinity and the judge shows `NaN` (checked) |
| `judge-missing` / `judge-doubled` | the judge event removed, or a second one at `05:17:40Z` | stop: `0 judge events match …` / `2 judge events match … (need exactly 1)` | the anchor must be unique |
| `redone-removed` | #312's reviewer rerun is removed | stop: `the window holds 61 runs, #150 shows 62` | the first mismatch is the run count |
| `bad-ts` | the same rerun's `ts` becomes `2026-12-15 sometime` | stop: `the ts of event ev-041 (line 41) doesn't parse, so its place in Spend.Ts's order is unknown` | no guessing at the order |
| `bad-ts-judge-stage` | adds a judge-stage event on #125 with `ts` `2026-12-16 sometime` | stop: `the ts of event ev-086 (line 87) doesn't parse, …` | checked before the judge-stage filter |
| `bad-ts-wait` | adds a tick wait on #125 with that `ts` | stop: `the ts of event ev-086 (line 87) doesn't parse, …` | checked before the wait filter |
| `bad-ts-no-issue` | adds an event with `issue` 0 and that `ts` | stop: `the ts of event ev-086 (line 87) doesn't parse, …` | checked before the issue filter |
| `bad-ts-wait-huge-int` | `bad-ts-wait` plus an unused field whose value is a raw JSON integer of 4,301 digits (valid JSON; written as text, since `json.dumps` can't in 3.12) | stop, one line only: `line 87 could not be decoded safely (Exceeds the limit (4300 digits) for integer string conversion: …), so the record is unknown` | Python's decoder can't read the line the judge keeps, so it isn't skipped. A loader that skipped every `ValueError` printed `verified` and the table instead (checked). Python only, not checked in .NET |
| `bad-ts-wait-nan` | `bad-ts-wait` plus `"cost_usd": NaN` (a raw JSON constant) | V | System.Text.Json rejects the line, so `EventReader.All` skips it and so does the command. With `no_constant` removed the replay stops: `the ts of event ev-086 (line 87) doesn't parse, …` (checked). Python only, not checked in .NET |

The failure split in the baseline names the right failure event in each case:
- a `no_output` move (#308);
- a crashed `inbox_brief` that is not a run but sets the cause (#309);
- a failed developer **rerun** that is itself named `review asked for changes` (#310): only the
  rerun after it gets `a failed run`;
- `no_output_retry` (#314, and #135, where it also names the reviewer rerun on that issue 8 minutes
  later, one event in between);
- the ux_designer crash on #125, which names both the ux_designer rerun and the first reviewer
  rerun after it;
- the usage-limit `needs_human`, which names the reviewer rerun with `fallback_from` `openai-codex`.

The lookup on the baseline prints the two events and, as their next model runs,
`01a28a74-2d4d-7b7b-9bab-56487ac6619a` and `01a28ab2-5f9a-70a2-acbd-d20e4726571b`. With that second
run removed, it names `01a28abc-129b-736e-9698-ebc25f4e863a` instead. On a log without any later
run of that stage, it prints `next run: none in the log (missing)`.

## The two quoted causes

**`01a28a41-…`: a ux_designer crash, "models.yml: role inbox_brief has unknown input 'inbox'
(plan, issue, pr, friction, draft)".** This is `ModelsConfig`'s load check
(`src/Factory.Core/Stages/ModelsConfig.cs`): `RoleConfig.Inputs` must contain every role's `input`.
models.yml gives `inbox_brief` and `inbox_chat` `input: inbox`. The list in the error has no `inbox`,
so the binary that crashed had models.yml with the inbox roles and code without
`RoleConfig.InboxInput`. On `main`, `RoleConfig.InboxInput = "inbox"` is in `Inputs`. It arrived
with ADR-080's inbox, merged in #137 at 2026-12-18 17:34 UTC, ten minutes before the crash. Any
stage that loads models.yml fails this way, which is why a ux_designer run reports an
`inbox_brief` error. The crash is a run (`crashed`), and #150 lists it as a redone run, so it was at least the
second ux_designer run on #125; #150 doesn't say which. It sets `a failed run` on #125 until another
cause event replaces it. Which later reruns it names is for the replay to say: the synthetic
baseline supplies one such history, which is not evidence that it happened.

**`01a28a94-…`: a reviewer needs_human, "Codex error: The usage limit has been reached".** On `main`,
models.yml gives `providers.codex` `fallback: claude`. When a provider error matches
`Tick.IsThrottledError` and the run has not switched yet, `StageRunner` *selects* the fallback inside
the same run and records `fallback_from` (ADR-085, merged in #144 at 2026-12-18 19:36 UTC, 22 minutes
after this event). It then checks that the fallback model is listed in the sandbox. Only if it is
does it *attempt* the same step again with that model. If the model isn't listed, the run ends
`needs_human` with `fallback_from` already set and the fallback model never called. And an attempted
fallback call can fail on its own. So the current code would select the fallback for this error and
try it if it is available. Whether that would have made the second reviewer run on #125 unnecessary
stays **unresolved**: the log can't say whether the fallback would have been listed or would have
succeeded then.

**What the log can show about which code ran.**
- `factory_sha` is the factory checkout's git HEAD when the run started (`FactoryVersion.Sha` in
  `src/Factory.Core/Stages/Revision.cs`, `git rev-parse HEAD`). It shows which checkout ran, not that
  the built binary matched it: a pulled checkout that wasn't rebuilt shows the new sha.
- `fallback_from` on an event is evidence that the runner **selected** a fallback, not that it
  called the fallback model, and not that the call succeeded. `StageRunner` sets it before it checks
  that the fallback model is listed in the sandbox. If the event's error says the fallback "isn't
  listed", the fallback model never ran. Without `fallback_from`, no fallback was selected in that run.
- `CrashLog.RecordAsync`'s `crashed` events carry no `factory_sha`, model, cost or `started_by` of
  their own (`started_by` is stamped by the log, `EventLog.Append`). So which code a crash came from
  stays unknown. The next model run's `factory_sha` (the lookup prints it) shows only the checkout
  at *that* run.

## What the data can and cannot establish

Until the command runs on the VPS, every number in its table is **not available to the developer**.
#150 itself fixes only the totals (62 runs, 38 redone, 61%, 75%) and 12 ids. Eleven of those 12 are on
#125 and #135, which suggests review loops and failures there, but the 12 are only the newest.

What the log can say:
- **Who launched an `other` rerun, when `started_by` is present** (`EventLog.ByTick` `tick`,
  `ByHuman` `human`, `ByCommand` `command`, `ByUi` `ui`). `StageCommand` stamps `human` unless
  `--started-by` says otherwise. `TickCommand` stamps `tick` unless it says `command`. That says who
  started the run, **not why**.
- **Why a review or critic asked for changes** is not in `events.jsonl`: the reasons are the findings
  posted on GitHub (the `## Review: changes requested` and `## Critique` comments). The log has only the
  `changes` outcome.

What it cannot decide, each with the record that is missing:
1. **Whether the 26 unpublished reruns and all 38 causes are what the judge saw.** The replay matches
   the aggregates and 12 ids. Missing record: the judge writing every evidence id and its cause
   (#150's body shows only `TakeLast(12)` and no causes).
2. **Whether `a failed run` came from a failure that mattered to this rerun.** The cause carries over
   from any stage's failure until another cause comes. The split prints the distance in minutes and
   events, which is only a hint. Missing record: a link from a rerun to the event that made the
   factory retry it (for example the retry's reason on the run's event).
3. **Which code a crash came from.** Missing record: `factory_sha` on `crashed` events, and a build
   identity for the binary (`factory_sha` is the checkout, not the build).
4. **Whether a usage-limit run was retried by the fallback or by a later tick.** `fallback_from`
   shows only that a fallback was selected, not that the fallback model was called or answered.
   Missing record: the model that actually answered, separate from the model first chosen.
5. **Whether a rerun after a decision was avoidable.** A review round may be the process working or a
   weak first draft. Missing record: the posted findings tied to the run that answered them (they are
   on GitHub, not in the log).
6. **Why an `other` rerun happened**, beyond who started it. Missing record: the reason a human or the
   tick started the run (for example, a manual re-run after a fix on the VPS).

## Follow-ups

Proposals for Daniel, not work done in this ticket:

- **Split the `reruns` number into decision rounds and failure retries.** Review and critic rounds,
  which the process intends, look the same as crash or throttle retries, and `a failed run` carries
  over until another cause comes. A separate failure-retry share with its own limit would point the
  judge at real friction. This changes ADR-083/ADR-084 and friction.yml, so it needs a new ADR and
  Daniel's change.
- **Write `factory_sha` on `crashed` events.** `CrashLog.RecordAsync` writes none, so a crash like the
  models.yml `unknown input` one can't be tied to the checkout that ran it. This is a small `src/`
  change with a test.
- **Publish every redone run's id and cause.** Write the judge's full evidence, with each run's cause,
  to a file or event, so a spike like this one can check all 38 runs, not just the newest 12.

This ticket changed no prompt, budget, threshold, detector or code.
