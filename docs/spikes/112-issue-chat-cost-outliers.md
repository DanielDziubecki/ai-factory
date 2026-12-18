# Spike #112: why some issue_chat turns cost far more than usual

The judge filed `cost-outlier:issue_chat` (#112): 4 issue_chat runs in 7 days cost more than
3 × the stage's median of $0.055 over 16 runs. This document says what the factory records about
a chat turn, what a turn's prompt carries, how the four flagged turns compare with typical ones,
and what that record can and cannot establish. It is read from the code on `main`; the developer
who wrote it could not read the VPS's `events.jsonl`, chat store or Langfuse, so every value only
the VPS holds is written **not available to the developer**, next to the read-only command that
prints it. No number here is estimated.

This spike changed no prompt, budget, threshold, detector or code: the only file it adds is this one.

## What a chat turn records

A turn's model run is one line in `events.jsonl`, written by `ChatTurn.Record`
(`src/Factory.Core/Chat/ChatTurn.cs`) and serialized by `EventLog.Append`
(`src/Factory.Core/Stages/EventLog.cs`).

**Set by `ChatTurn.Record` on a `replied` event:** `ts`, `repo`, `issue`, `stage` (`issue_chat`),
`actor` (`issue_chat`), `family` (the role's provider), `model`, `outcome` (`replied`),
`tokens_in` (`PiOutput.InputTokens`), `tokens_out` (`PiOutput.OutputTokens`), `cost_usd`
(`PiOutput.CostUsd`, Pi's own estimate) and `duration_ms` (the `Stopwatch` around
`ChatTurn.RunPiAsync`, so it covers the whole `pi -p` run, tool calls included). `error` is set
too, but is null on a `replied` event.

**Added or dropped when the event is written:**
- `id`: `StageEvent.Id` defaults to `StageEvent.NewId()` (a version-7 GUID), so every event has one.
- `job_id` and `started_by`: `EventLog.Append` stamps them from the log. `UiChat.TurnAsync`
  (`src/Factory.Cli/UiChat.cs`) builds the turn's log with `.For(EventLog.NewJobId(), EventLog.ByUi)`,
  so a turn's events share one `job_id` and say `started_by: ui`. The `job_id` groups the turn's
  own events (its `gate_*` verdict when the gate ran, then the `replied` or `failed` run); it is
  not a model trace and links to no run file.
- Null fields are left out of the line (`EventLog`'s `JsonIgnoreCondition.WhenWritingNull`): a
  `replied` event has no `error` key.

**Never written for a chat turn** (fields `StageEvent` has but `ChatTurn.Record` does not set):
`trace_id`, `revision`, `factory_sha`, `pi_version` (and `attempt`, `pr`, `summary`, `reason`).
`RunPiAsync` starts no `Activity`, so there is no Langfuse trace to look up either.

**What is lost before the event is written:**
- **No run file.** `ChatTurn.RunPiAsync` builds `new AgentCall(..., worktree, OnLine: live.Line)`
  with no `StreamTo`. Per the `AgentCall` doc (`src/Factory.Core/Stages/AgentRunner.cs`), `StreamTo`
  is the file that keeps Pi's stdout line by line (`RunFiles`); without it Pi's event stream goes
  only to `ChatLive.Line` for the page and is gone after the turn. Nothing counts the turn's tool
  calls (`ChatLive` keeps only the current tool's name for display).
- **Only the last assistant message's usage.** `PiOutput.Parse` (`src/Factory.Core/Stages/PiOutput.cs`)
  loops over every `message_end` with role `assistant` and keeps the *last* one: its text, its
  usage and its `cost.total`. Earlier assistant messages of the same run (one per tool-call round)
  are overwritten, not summed.
- **The cache split.** `PiOutput.Parse` sets `InputTokens = input + cacheRead + cacheWrite` and
  keeps `CacheReadTokens` and `CacheWriteTokens` on the record, but `ChatTurn.Record` writes only
  `tokens_in`, so the event can't say how much of the recorded input was a cache read (cheap) and
  how much a cache write or fresh input (dear).

**Unknown from the code:** whether the last `message_end`'s usage covers one model call or the
whole `claude-code` session depends on the provider. The Pi fixtures
(`tests/Factory.Core.Tests/Fixtures/pi/claude.jsonl`, `openai.jsonl`) were recorded with
`--no-tools`, a single call, so they can't tell. Until that is known, `tokens_in` and `cost_usd`
of a chat turn with tool calls may be either the last call's or the turn's total. So a recorded
`tokens_in` is not known to be the turn's initial prompt, nor the cumulative input across its calls.

## What a turn's prompt carries

Only the first row is fixed; every other part varies with the issue, its PR, its log and the
conversation. Every turn is a fresh `pi -p` run (`ChatTurn.RunPiAsync`), so the prompt resends all of the
following each time (`ChatPrompt.Build`, `src/Factory.Core/Chat/ChatPrompt.cs`; the inputs from
`ChatContext.Inputs`, `src/Factory.Core/Chat/ChatContext.cs`, read fresh by `GitHubChatWorld.ReadAsync`):

| Part | From | Limit the code applies |
| --- | --- | --- |
| Role prompt and the proposal's JSON Schema (the only fixed part: the same text on every turn of every issue) | `factory/prompts/issue-chat.md`, `chat-proposal.schema.json`, in `ChatPrompt.Build` | no cap |
| The factory's facts (issue, status, origin, commands it takes, PR head, worktree) | `ChatContext.Facts` | no cap (a few short lines) |
| The issue's title and body, and every comment | `IssueStage.Inputs` (`src/Factory.Core/Stages/IssueStage.cs`), called with no `only` filter | no cap: all comments, each in full |
| The PR's title and body, and every PR comment, when there is a factory PR | `PullRequests.Inputs` (`src/Factory.Core/Stages/Review.cs`) | no cap |
| The PR's diff | `PullRequests.CutDiff` | a diff over `PullRequests.MaxDiffChars` = 80,000 characters keeps at most 80,000: cut after the last line end before that point, or mid-line at exactly 80,000 when there is none; a one-line notice ("the diff is cut here: N of M characters…") is then appended, so the block can be slightly over 80,000 |
| The page's sentence on why the issue waits, when there is one | `ChatContext.Inputs` (`waitSummary`), fed by `UiCommand`'s `WaitText` (`src/Factory.Cli/UiCommand.cs`) | `ChatContext.Inputs` adds no cut of its own, but the text is already cut upstream: `WaitText` takes the waiting item's `Summary` from the page's last `Dashboard` view, built with `Dashboard.Clean(…, SummaryMax)` (`Dashboard.SummaryMax` = `HumanBrief.Stored` = 500 characters); when that summary is empty it falls back to the item's `Why`, or for an issue that doesn't wait for Daniel the pipeline row's `Why` (reason texts the page builds, mostly cut to `Dashboard.TextMax` = 240) |
| The issue's event lines from `events.jsonl` (chat turns and tick waits left out) | `ChatContext.Lines` | the newest `ChatContext.EventsShown` = 60 lines. Each line is a time plus `Dashboard.Say`'s sentence, cut to `Dashboard.TextMax` = 240 characters; that sentence can already quote the event's `error` or `reason`. Then each `summary`, `reason` or `error` the sentence doesn't already contain is appended as its own detail, each cut to `FieldMax` = 400 characters. So a line is at most about 240 + 3 × 400 characters plus labels, and the count varies with the issue's history |
| The conversation so far | `ChatPrompt.Build` | a trimming rule, not a hard cap: newest messages first while the total stays within `ChatPrompt.HistoryChars` = 40,000 characters, but the newest message is always kept even if it alone is longer |
| Daniel's new message | `ChatPrompt.Build`, "Daniel's new message" | `UiChat.MessageMax` = 4,000 characters (`src/Factory.Cli/UiChat.cs`) |

On top of the prompt, the agent may read files in the read-only worktree with the `read_only`
tools (`read`, `grep`, `find`, `ls`; `factory/config/models.yml`). What it reads is added to the
model's context and is in no record (see above).

## Flagged turns versus typical turns

The cohort is the one `Detectors.CostOutliers` (`src/Factory.Core/Friction/Detectors.cs`) judged:
events with `stage` and `actor` both `issue_chat`, a `model`, an `outcome` other than
`budget_exceeded` and a `cost_usd` above 0, in the 7 days (`friction.yml window_days`) up to the
judge run that wrote #112's body. Two medians matter and differ:

- **The judge's median** is over all 16 runs, the four flagged ones included. `Detectors.CostOutliers`
  compares each run with 3 × the *unrounded* median and only then rounds the median to three
  decimals for the text, which #112 shows as $0.055. The ratio column divides by the unrounded
  median, so it is not a ratio to exactly $0.055.
- **The typical-turn median** (last row) is over the 12 runs left when the four are taken out.

| Event id | Issue | cost_usd | Ratio to the judge's median (shown as $0.055) | tokens_in | tokens_out | duration_ms |
| --- | --- | --- | --- | --- | --- | --- |
| `01a27f5d-f46c-79b4-ae17-89dc87e788fc` | job-radar#16 | not available to the developer | not available to the developer | not available to the developer | not available to the developer | not available to the developer |
| `01a27fa9-c34f-79fd-b62c-a8c7bfbd6b53` | job-radar#14 | not available to the developer | not available to the developer | not available to the developer | not available to the developer | not available to the developer |
| `01a27fdb-28a4-7517-9b51-d1edd6218ab6` | job-radar#14 | not available to the developer | not available to the developer | not available to the developer | not available to the developer | not available to the developer |
| `01a28323-562a-7aa1-bf37-21246f92c23e` | job-radar#21 | not available to the developer | not available to the developer | not available to the developer | not available to the developer | not available to the developer |
| Median of the typical turns | — | not available to the developer | not available to the developer | not available to the developer | not available to the developer | not available to the developer |

What #112 itself fixes: each flagged run cost more than 3 × the judge's unrounded median
(`friction.yml` `cost_outlier.factor` 3.0), a median the issue displays as $0.055; the cohort was
16 runs (at least `min_runs` 6). No exact dollar cutoff follows from the rounded figure.

### The command that fills it in

Run on the VPS (it needs only `python3`, which Ubuntu ships). It only reads `events.jsonl`
(`python3 -I`, standard library only, no network, no write). Everything it matches on is written
into it from #112 by hand, never read from issue text at run time: the four ids, the repo and issue
number, the fingerprint and count, the published minute (`2026-12-18 05:17` UTC), the 16 runs and
the $0.055.

It refuses to print a table it can't tie to #112's snapshot:

1. **The judge event.** `FrictionIssues.Event` writes one event per issue the judge opens or
   updates, with the judge's `now` as `ts` (the same `now` that `FrictionIssues.Body` prints as
   "as of … UTC"). The command takes the event with `stage: judge`, `repo` and `issue` of #112,
   outcome `friction_opened` or `friction_updated`, `reason: "cost-outlier:issue_chat count 4"`
   and a `ts` in the published UTC minute, and needs exactly one. A later update of #112 or a new
   issue that also says count 4 doesn't match.
2. **The cohort.** It rebuilds the window `(ts − 7 days, ts]` with `Detectors.CostOutliers`'
   filter and `Detectors.Find`'s bounds (`ts > from && ts <= now`) and needs exactly 16 runs, a median that the judge would display as `0.055`, all four
   flagged ids in it, and the runs above 3 × the median to be exactly those four. The display
   check copies the judge's rounding, not Python's: .NET's `median.ToString("0.000")` rounds the
   number's 15-significant-digit form half away from zero (0.0545 shows as `0.055`), while
   Python's `f"{x:.3f}"` rounds the exact binary value (0.0545 shows as `0.054`). The command
   therefore rounds `f"{x:.15g}"` with `Decimal` and `ROUND_HALF_UP`; that rule agreed with .NET 10's
   output on 300,000 sampled values, half-way cases included. The ratios and the outlier test use
   the unrounded median, as the judge does.
3. **Timestamps at full precision.** `Spend.Ts` reads `ts` as a `DateTimeOffset`, which keeps
   100 ns ticks, and System.Text.Json writes up to 7 fractional digits. Python's
   `datetime.fromisoformat` keeps only 6 (3.11+) or rejects 7 (3.10 and older), so a run one tick
   from a bound could land on the wrong side. The command therefore parses `ts` itself into an
   integer count of UTC 100 ns ticks (0 to 7 fractional digits, `Z` or `±hh:mm`). A `ts` with
   no offset, an offset beyond `DateTimeOffset`'s ±14:00, a UTC instant outside its range
   (0001-01-01 to 9999-12-31) or anything else that doesn't parse is skipped, as before. That
   integer is used for the window, the judge's minute and the prior-replies order. It prints both window bounds in UTC with 7 fractional digits.
4. Otherwise it stops with "the historical cohort could not be verified: …" and the reason (for
   example a rotated log), and prints no medians.

It then prints one row per flagged id and the typical-turn medians, plus two context columns used
below. **Prior logged replies on the issue** counts the issue's earlier `issue_chat` `replied`
events in the whole log; it is *not* the conversation's length (see hypothesis 4). **Same-job
events** lists the outcomes of the other events with the turn's `job_id`: a `gate_*` outcome there
means the injection gate ran in that turn, not why it ran.

```bash
python3 -I - ~/.local/state/factory/events.jsonl <<'PY'
import json, sys, statistics
from decimal import Decimal, ROUND_HALF_UP
import re
from datetime import datetime

# what #112 states, written in by hand (never read from issue text)
FLAGGED = ["01a27f5d-f46c-79b4-ae17-89dc87e788fc", "01a27fa9-c34f-79fd-b62c-a8c7bfbd6b53",
           "01a27fdb-28a4-7517-9b51-d1edd6218ab6", "01a28323-562a-7aa1-bf37-21246f92c23e"]
REPO, ISSUE, FINGERPRINT, COUNT = "DanielDziubecki/ai-factory", 112, "cost-outlier:issue_chat", 4
PUBLISHED_MINUTE = "2026-12-18 05:17"     # "as of ... UTC" in #112's body
RUNS, MEDIAN_SHOWN, FACTOR, STAGE, WINDOW_DAYS = 16, "0.055", 3.0, "issue_chat", 7

# An event's ts as whole UTC 100 ns ticks (an int), like Spend.Ts's DateTimeOffset: System.Text.Json
# writes 0 to 7 fractional digits and a Z or +hh:mm offset. datetime keeps only 6, so the fraction
# is read here. No offset, an offset beyond DateTimeOffset's +-14:00, a UTC instant outside
# DateTimeOffset's range, or anything else that doesn't parse: None (the event is skipped).
TICKS_PER_SECOND, TICKS_PER_DAY = 10_000_000, 86_400 * 10_000_000
MAX_TICKS = 3_652_059 * TICKS_PER_DAY - 1   # DateTime.MaxValue.Ticks: 9999-12-31T23:59:59.9999999
TS = re.compile(r"(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2}):(\d{2})(?:\.(\d{1,7}))?(Z|[+-]\d{2}:\d{2})", re.ASCII)

def ticks(s):
    m = TS.fullmatch(s) if isinstance(s, str) else None
    if m is None:
        return None
    y, mo, d, h, mi, sec = (int(g) for g in m.groups()[:6])
    try:
        day = datetime(y, mo, d, h, mi, sec).toordinal() - 1   # also rejects a 30 February or hour 24
    except ValueError:
        return None
    t = day * TICKS_PER_DAY + (h * 3600 + mi * 60 + sec) * TICKS_PER_SECOND + int((m.group(7) or "").ljust(7, "0"))
    if m.group(8) != "Z":
        oh, om = int(m.group(8)[1:3]), int(m.group(8)[4:6])
        if om > 59 or oh * 60 + om > 14 * 60:
            return None
        t -= (1 if m.group(8)[0] == "+" else -1) * (oh * 60 + om) * 60 * TICKS_PER_SECOND
    return t if 0 <= t <= MAX_TICKS else None

def ts(e):
    return ticks(e.get("ts"))

def utc(t, digits=7):   # ticks as "YYYY-MM-DDTHH:MM:SS.fffffffZ" (digits=7) or "YYYY-MM-DD HH:MM" (digits=None)
    day, rest = divmod(t, TICKS_PER_DAY)
    sec, frac = divmod(rest, TICKS_PER_SECOND)
    date = datetime.fromordinal(day + 1).strftime("%Y-%m-%d")
    if digits is None:
        return f"{date} {sec // 3600:02d}:{sec % 3600 // 60:02d}"
    return f"{date}T{sec // 3600:02d}:{sec % 3600 // 60:02d}:{sec % 60:02d}.{frac:07d}Z"

def stop(why):
    sys.exit("the historical cohort could not be verified: " + why)

events = []
with open(sys.argv[1], encoding="utf-8") as f:
    for line in f:
        try:
            e = json.loads(line)
        except ValueError:
            continue
        if isinstance(e, dict) and ts(e) is not None:
            events.append(e)

# 1. the judge event that wrote the body #112 shows (FrictionIssues.Event: its ts is the judge's `now`)
judge = [e for e in events if e.get("stage") == "judge" and e.get("repo") == REPO and e.get("issue") == ISSUE
         and e.get("outcome") in ("friction_opened", "friction_updated")
         and e.get("reason") == f"{FINGERPRINT} count {COUNT}"
         and utc(ts(e), None) == PUBLISHED_MINUTE]
if len(judge) != 1:
    stop(f"{len(judge)} judge events match {REPO}#{ISSUE}, '{FINGERPRINT} count {COUNT}' at {PUBLISHED_MINUTE} UTC (need exactly 1)")
now = ts(judge[0])
start = now - WINDOW_DAYS * TICKS_PER_DAY   # Detectors.Find: from = now - WindowDays, kept: from < ts <= now
print(f"judge event {judge[0].get('id')} ({judge[0].get('outcome')}); window ({utc(start)}, {utc(now)}]")

def cost(e):
    c = e.get("cost_usd")
    return c if isinstance(c, (int, float)) and not isinstance(c, bool) and c > 0 else 0

# 2. Detectors.CostOutliers' cohort: model set, actor == stage, outcome not budget_exceeded, cost > 0, in the window
cohort = [e for e in events if e.get("stage") == STAGE and e.get("actor") == STAGE and e.get("model") is not None
          and e.get("outcome") != "budget_exceeded" and cost(e) > 0 and start < ts(e) <= now]
if len(cohort) != RUNS:
    stop(f"the window holds {len(cohort)} costed {STAGE} runs, #112 reports {RUNS} (log rotated or edited?)")
median = statistics.median(cost(e) for e in cohort)
def shown(x):   # what .NET's x.ToString("0.000") prints: 15 significant digits, then half away from zero
    return str(Decimal(f"{x:.15g}").quantize(Decimal("0.001"), rounding=ROUND_HALF_UP))
if shown(median) != MEDIAN_SHOWN:   # Detectors.CostOutliers shows median.ToString("0.000")
    stop(f"the cohort's median {median!r} displays as ${shown(median)}, not the published ${MEDIAN_SHOWN}")
byid = {e.get("id"): e for e in cohort}
missing = [i for i in FLAGGED if i not in byid]
if missing:
    stop("flagged id(s) not in the cohort: " + ", ".join(missing))
outliers = sorted(e.get("id") for e in cohort if cost(e) > FACTOR * median)
if outliers != sorted(FLAGGED):
    stop("the cohort's outliers are not exactly the four flagged ids: " + ", ".join(outliers))
print(f"verified: {len(cohort)} runs, unrounded median {median!r} (shown as ${MEDIAN_SHOWN}), outliers = the 4 flagged ids")

# 3. the table
def show(v):
    return "n/a" if v is None else str(v)

print("id | issue | cost_usd | ratio to unrounded median | tokens_in | tokens_out | duration_ms | prior logged replies on the issue | same-job events")
for i in FLAGGED:
    e = byid[i]
    earlier = sum(1 for x in events if x.get("stage") == STAGE and x.get("actor") == STAGE and x.get("outcome") == "replied"
                  and x.get("repo") == e.get("repo") and x.get("issue") == e.get("issue") and ts(x) < ts(e))
    same = ",".join(str(x.get("outcome")) for x in events
                    if x.get("job_id") is not None and x.get("job_id") == e.get("job_id") and x is not e) or "-"
    print(f"{i} | {e.get('repo')}#{e.get('issue')} | {cost(e):.6f} | {cost(e) / median:.2f} | "
          f"{show(e.get('tokens_in'))} | {show(e.get('tokens_out'))} | {show(e.get('duration_ms'))} | {earlier} | {same}")

typical = [e for e in cohort if e.get("id") not in FLAGGED]
def med(key):
    vals = [e[key] for e in typical if isinstance(e.get(key), (int, float)) and not isinstance(e.get(key), bool)]
    return None if not vals else statistics.median(vals)
tc = med("cost_usd")
print(f"median of the {len(typical)} typical runs | - | {'n/a' if tc is None else f'{tc:.6f}'} | {'n/a' if tc is None else f'{tc / median:.2f}'} | "
      f"{show(med('tokens_in'))} | {show(med('tokens_out'))} | {show(med('duration_ms'))} | - | -")
PY
```

It was checked on synthetic `events.jsonl` files (16 costed runs including the four ids; a run
before the window, a run after the judge, a `budget_exceeded`, a zero-cost and a system-actor
event that must be left out; an unparsable line; an earlier count-2 judge event):

- the plain log: it found the 16 runs and printed the medians of all 16 and of the other 12 as
  worked out by hand;
- a later count-4 update of #112 and a new issue at count 4, two days on: ignored, same table;
- two typical runs removed (a partial cohort of 14): stopped, "holds 14 … #112 reports 16";
- one flagged id replaced by another costly run: stopped, "flagged id(s) not in the cohort";
- the judge event removed, or a second one in the same minute: stopped, "0 (or 2) judge events
  match";
- a rounding boundary: a cohort whose two middle costs are both 0.0545 (median 0.0545, which the
  judge displays as $0.055 and Python's `:.3f` as 0.054): verified and printed, ratios to 0.0545;
  a cohort with median 0.0544 (displayed as $0.054): stopped, "displays as $0.054".

Timestamp checks, run with Python 3.12. Each one is a separate log: the **timestamp baseline**
below, plus exactly the one line or one change that the case names.

The timestamp baseline (one JSON object per line; flagged and typical runs all have `stage` and
`actor` `issue_chat`, `model` `m`, `outcome` `replied`, `repo` `DanielDziubecki/job-radar`):

| Line | `id` | `ts` | Other fields |
| --- | --- | --- | --- |
| judge | `judge-112` | `2026-12-18T05:17:30.1234564+00:00` (now; its 7th digit is 4, so one tick either side keeps the first six digits) | `stage`/`actor` `judge`, `repo` `DanielDziubecki/ai-factory`, `issue` 112, `outcome` `friction_opened`, `reason` `cost-outlier:issue_chat count 4` |
| earlier judge | `judge-112-count2` | `2026-12-16T09:00:00Z` | as the judge line, `reason` `cost-outlier:issue_chat count 2` |
| flagged | `01a27f5d-f46c-79b4-ae17-89dc87e788fc` | `2026-12-15T10:00:00.1234565Z` (T) | `issue` 16, `cost_usd` 0.20 |
| flagged | `01a27fa9-c34f-79fd-b62c-a8c7bfbd6b53` | `2026-12-13T08:00:00Z` | `issue` 14, `cost_usd` 0.25 |
| flagged | `01a27fdb-28a4-7517-9b51-d1edd6218ab6` | `2026-12-14T08:00:00Z` | `issue` 14, `cost_usd` 0.30 |
| flagged | `01a28323-562a-7aa1-bf37-21246f92c23e` | `2026-12-17T10:00:00.5Z` | `issue` 21, `cost_usd` 0.35 |
| typical ×12 | `typical-01` … `typical-12` | `2026-12-DDT12:00:00Z`, DD = 12, 13, … 17, 12, 13, … 17 in turn | `issue` 101 … 112, `cost_usd` 0.040, 0.042, … 0.062 (steps of 0.002) |
| left out | `before-window`, `after-judge`, `budget`, `zero-cost`, `system` | `2026-12-10T12:00:00Z`, `2026-12-18T06:00:00Z`, then `2026-12-16T12:00:00Z` ×3 | `cost_usd` 0.05, except `budget` (`outcome` `budget_exceeded`), `zero-cost` (`cost_usd` 0) and `system` (`actor` `system`) |
| unparsable | — | — | the line `not json at all` |

On the baseline the command prints exactly (the four flagged rows' prior-replies values are
0, 0, 1, 0: `01a27fdb-…` follows `01a27fa9-…` on job-radar#14):

```
judge event judge-112 (friction_opened); window (2026-12-11T05:17:30.1234564Z, 2026-12-18T05:17:30.1234564Z]
verified: 16 runs, unrounded median 0.055 (shown as $0.055), outliers = the 4 flagged ids
id | issue | cost_usd | ratio to unrounded median | tokens_in | tokens_out | duration_ms | prior logged replies on the issue | same-job events
01a27f5d-f46c-79b4-ae17-89dc87e788fc | DanielDziubecki/job-radar#16 | 0.200000 | 3.64 | n/a | n/a | n/a | 0 | -
01a27fa9-c34f-79fd-b62c-a8c7bfbd6b53 | DanielDziubecki/job-radar#14 | 0.250000 | 4.55 | n/a | n/a | n/a | 0 | -
01a27fdb-28a4-7517-9b51-d1edd6218ab6 | DanielDziubecki/job-radar#14 | 0.300000 | 5.45 | n/a | n/a | n/a | 1 | -
01a28323-562a-7aa1-bf37-21246f92c23e | DanielDziubecki/job-radar#21 | 0.350000 | 6.36 | n/a | n/a | n/a | 0 | -
median of the 12 typical runs | - | 0.051000 | 0.93 | n/a | n/a | n/a | - | -
```

Below, **W** is that first (window) line, **V** is that second (`verified: 16 runs, …`) line followed
by the same table, and **S17** is the stop line
`the historical cohort could not be verified: the window holds 17 costed issue_chat runs, #112 reports 16 (log rotated or edited?)`.
Every log prints W first.

Window cases: each adds one extra costed typical run (`id` `extra`, `issue` 300, `cost_usd` 0.05,
otherwise like a typical run) with this `ts`:

| Extra run's `ts` | Expected after W | Why (`Detectors.Find`: `ts > from && ts <= now`) |
| --- | --- | --- |
| `2026-12-11T05:17:30.1234563Z` (start − 1 tick) | V | before the window |
| `2026-12-11T05:17:30.1234564Z` (start) | V | `from` itself is excluded |
| `2026-12-11T05:17:30.1234565Z` (start + 1 tick) | S17 | inside |
| `2026-12-18T05:17:30.1234563Z` (now − 1 tick) | S17 | inside |
| `2026-12-18T05:17:30.1234564Z` (now) | S17 | `now` itself is included |
| `2026-12-18T05:17:30.1234565Z` (now + 1 tick) | V | after the judge |
| `2026-12-17T00:00:00Z` (no fractional digits) | S17 | inside |
| `2026-12-11T06:17:31+02:00` (04:17:31 UTC; its clock reads inside) | V | before the window by its UTC instant |
| `2026-12-11T04:17:31-02:00` (06:17:31 UTC; its clock reads before) | S17 | inside by its UTC instant |
| `2026-12-18T07:17:29+02:00` (05:17:29 UTC; its clock reads after) | S17 | inside by its UTC instant |
| `2026-12-18T04:17:31-02:00` (06:17:31 UTC; its clock reads inside) | V | after the judge by its UTC instant |
| `2026-12-17T00:00:00` (no offset) | V | skipped, as `ts()` always did |
| `2026-12-17 sometime` (unparsable) | V | skipped |
| `2026-12-17T12:00:00+14:01` (offset beyond ±14:00) | V | skipped, as `DateTimeOffset` rejects it |
| `2026-12-17T12:00:00.12345678Z` (8 fractional digits) | V | skipped (not what System.Text.Json writes) |

Judge cases:

| Change to the baseline | Expected |
| --- | --- |
| the judge's `ts` rewritten as `2026-12-18T07:17:30.1234564+02:00` | W, then V (same minute and window by its UTC instant) |
| one more judge line, otherwise like `judge-112` (`id` `bad-judge`), with `ts` `0001-01-01T00:00:00+01:00` (before `DateTimeOffset`'s range in UTC) | W, then V: skipped, no traceback |
| the same with `ts` `9999-12-31T23:59:59-01:00` (after the range in UTC) | W, then V: skipped, no traceback |
| the same with `ts` `2026-12-18T19:18:30+14:01` (05:17:30 UTC, offset beyond ±14:00) | W, then V: skipped, not a second match |

Prior-replies cases: each adds one uncosted `issue_chat` `replied` event (`id` `reply`, no `cost_usd`,
so the cohort stays 16) on the named flagged run's issue. Every log prints W, then V's lines with
only the named row's "prior logged replies on the issue" value changed as shown:

| Case | Flagged run's `ts` | Reply's `ts` | Value on that row |
| --- | --- | --- | --- |
| same instant, reply's clock reads later | `01a27f5d-…` as baseline, T | `2026-12-15T12:00:00.1234565+02:00` | 0 |
| same instant, reply's clock reads earlier | `01a27f5d-…` rewritten `2026-12-15T12:00:00.1234565+02:00` | `2026-12-15T10:00:00.1234565Z` | 0 |
| same instant, other offset, trailing zeros, reply's clock reads later | `01a28323-…` as baseline, `2026-12-17T10:00:00.5Z` | `2026-12-17T12:00:00.5000000+02:00` (on job-radar#21) | 0 |
| same instant, fewer digits, reply's clock reads earlier | `01a28323-…` rewritten `2026-12-17T12:00:00.5000000+02:00` | `2026-12-17T10:00:00.5Z` (on job-radar#21) | 0 |
| T − 1 tick | `01a27f5d-…` as baseline, T | `2026-12-15T10:00:00.1234564Z` | 1 |
| T + 1 tick | `01a27f5d-…` as baseline, T | `2026-12-15T10:00:00.1234566Z` | 0 |

The checks tell faulty parsers apart: the earlier `fromisoformat` command verifies the start + 1 tick
log, stops on the now + 1 tick log, prints 0 for T − 1 tick and counts the 8-digit run; a parser
that ignores the offset gets every row whose clock reads on the other side wrong (including the
judge in `+02:00`, and 1 instead of 0 where the reply's clock reads earlier); and a parser without
the range checks raises a traceback on the out-of-range judge lines and stops with "2 judge events
 match" on the `+14:01` one.

To see one event in full: `grep -F '01a28323-562a-7aa1-bf37-21246f92c23e' ~/.local/state/factory/events.jsonl`.

## What the data can and cannot establish

### Observed differences

None yet: the table above is empty until the command is run on the VPS. The only observation
available here is #112's own: four runs on three issues of job-radar (#14 twice, #16, #21), each
above 3 × the judge's unrounded median, which the issue displays as $0.055.

### Possible causes, and whether events.jsonl can tell them apart

These are hypotheses, not findings. For each (the judge's three, plus a long conversation): the
pattern of recorded metrics that would be consistent with it, and whether `events.jsonl` alone can
decide it. `tokens_in` and `cost_usd` each cover either a turn's last call or the whole turn (see
"Unknown from the code"), with no split by prompt part, cache use or call, so no pattern below identifies
which input drove a cost. A recorded `tokens_in` is the input the provider counted for whatever
span it reports; it is not known to be the turn's initial prompt or its cumulative input.

1. **An input that grew** (a long issue thread, many PR comments, a large PR diff, many or long
   event lines, a long conversation; all of these vary per issue and per turn).
   Consistent pattern: high `tokens_in`, ordinary `tokens_out`; the same issue's later turns stay
   high. **events.jsonl can't decide it.** `tokens_in` is one recorded total with no split by
   input, over a span that is unknown (the last call or the whole turn), and the issue's comments
   and PR are not in the log. Missing record: **per-input sizes** (characters of
   each `StageInput`, the diff before and after `CutDiff`, the history kept) written on the turn.
2. **A loop of tool calls** (the agent reads file after file in the worktree; what it reads is
   variable context too).
   Consistent pattern: long `duration_ms`, many tokens; but because `PiOutput.Parse` keeps only the
   last assistant message's usage, a tool-heavy turn may even show *ordinary* tokens with a high
   cost, or high cost and tokens, depending on what the provider reports (unknown, above).
   **events.jsonl can't decide it.** Nothing counts tool calls and Pi's stream is not kept.
   Missing record: a **run file** (`AgentCall.StreamTo`) or a **tool-call count**, and a
   **per-call trace** of usage.
3. **A prompt that reads too much** (the fixed part, the role prompt and the schema, is the same
   on every turn). Consistent pattern: a large fixed part raises every turn's `tokens_in`, typical
   ones included, so it would lift the median rather than make outliers on its own. **events.jsonl
   can only weigh against an explanation based on the recorded token total:** if typical turns'
   recorded `tokens_in` sit near the flagged ones', that recorded number is not what sets the four
   apart. It says nothing either way about the initial prompt's size or the cumulative input across
   the turn's calls: `PiOutput.Parse` keeps only the last assistant message's usage, and the span
   the provider counted is unknown, so both stay unresolved. Nor can it show which inputs did or
   didn't contribute, because the same total can be made of different parts and cache reads and
   writes cost differently. Missing records: **per-input sizes**, **per-call usage** and the
   **cache split** per call.
4. **A long conversation history** (up to about 40,000 characters of earlier messages, resent each
   turn). Consistent pattern: `tokens_in` rising turn by turn within one conversation, the flagged
   turns late in it. **events.jsonl can't decide it, and can't even say how long the conversation
   was.** The command's "prior logged replies on the issue" column is not a conversation length:
   starting a new chat (`UiChat`'s `/chat/new` route, `ChatStore.Archive`) moves the old
   conversation aside but leaves the event log as it was, so a high count can belong to a fresh
   chat; and `ChatTurn.RunAsync` saves Daniel's message and the agent's reply to the history for
   unsuccessful turns too (a refused budget, a gate stop, a failed or stopped run), so the history
   can hold messages the count of `replied` events misses. The chat files
   (`~/.local/state/factory/chats/`, archived ones kept beside them as `*.done.json`) hold the
   messages but not which of them a given turn's prompt kept. Missing record: the **session
   boundary** (which conversation a turn belonged to) and the **history kept** in that turn's
   prompt (messages and characters after `ChatPrompt.Build`'s trimming; a per-input size).

Two further limits apply to every hypothesis. A `gate_*` event with the turn's `job_id` shows that
the injection gate ran in that turn, and no more: `ChatTurn.AnswerAsync` runs it when the
conversation has no stored gate result, when the inputs' hash differs from the stored one, or when
the stored verdict was not clean, and the event doesn't say which. So it is not proof that the
inputs changed; that would need the turn's input hash or a snapshot of its inputs compared with
the previous turn's. (The gate's cost is not in the run's `cost_usd`, so it can't explain an
outlier either.) And the cache split is dropped, so a turn that missed the prompt cache (a cache write) can cost
more for the same `tokens_in`. Neither can be told from the `replied` event alone.

## Follow-ups

Proposals for Daniel, not work done in this ticket:

- **Show cost, tokens and duration in cost-outlier friction evidence.** `Detectors.ToEvidence`
  takes its detail only from `error`, `summary` or `reason`, so a costly but successful run shows
  no numbers in the issue. Add cost, ratio to the stage median, tokens in and out and duration.
- **Trace chat turns.** Start an `Activity` in `ChatTurn.RunPiAsync`, keep a run file (`StreamTo`),
  and write `trace_id`, the cache split and a tool-call count on the turn's event, so a turn can be
  diagnosed like a stage run.
- **Let `factory diagnose` find a run by event id.** Friction evidence always carries the event id,
  but `DiagnoseCommand` takes only `--trace` or `--last`, so an untraced run like these can't be
  diagnosed from its own evidence line.

This ticket changed no prompt, budget, threshold or code.
