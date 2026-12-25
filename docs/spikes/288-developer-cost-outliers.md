# Spike #288: why some developer runs cost far more than usual

The judge filed `cost-outlier:developer` (#288): 14 developer runs in the 7 days up to
2026-12-25 05:17 UTC cost more than 3 × the stage's median, shown as $1.669, over 231 runs. Each
flagged run cost $5.0–7.6, read 8–16 M tokens in, wrote 60–125 k out and ran 30–60 min; one timed
out. This document says what the factory records about a developer run, how the flagged runs compare
with typical ones, which explanations those records can and cannot decide, and recommends one change.

It is read from the code on `main`. The developer who wrote it could not read the VPS's
`events.jsonl`, run files (`~/.local/state/factory/runs`), Langfuse or job-radar's GitHub, so every
value only the VPS holds is written **not available to the developer**, next to the read-only command
that prints it. No number here is estimated; the one derived bound (the cache-read share below) is
worked out from #288's own figures with the formula the code uses, and says so.

**This spike changes nothing else.** The only file it adds is this one: no file under `factory/**`,
`src/**`, `tests/**`, `scripts/**`, `.github/**` or `products/**` changes.

**Expect tool-call counts to be missing for the flagged runs.** Tool calls can only be counted from a
run file, and `RunFiles` keeps only the newest `RunFiles.Keep` = 100 files (`RunFiles.Prune`, one file
per *attempt* of *any* stage of *any* product). The flagged runs are from 12-22 to 12-24; with the
factory running two products, they have most likely been pruned by the time this is read. The
comparison then uses the newest developer runs whose files are still kept, flagged by the judge's next
run or typical; the snapshot command prints the newest typical runs' trace ids for that.

## What a developer run records

### The event (`events.jsonl`)

`StageRunner.Finish` (`src/Factory.Core/Stages/StageRunner.cs`) appends one `StageEvent` per stage
run, whatever its end (done, escalate, needs_human, timeout, provider error). For a developer run it
sets `ts`, `repo`, `issue`, `stage` and `actor` (`developer`), `family`, `model`, `outcome`,
`attempt` (the attempts used, left out when no model ran), `fallback_from` (the provider whose usage
limit sent the run elsewhere, ADR-085), `limit_resets`, `trace_id` (the run's Langfuse trace),
`error` (masked), `rejected` (the first schema rejection's errors, ADR-132), `revision`,
`factory_sha`, `pi_version`, and:

- `tokens_in`, `tokens_out`, `cost_usd` from `RunRecord.Used`: since ADR-139 the **sum over every
  model call of every attempt** of the run. `PiOutput.Parse` (`src/Factory.Core/Stages/PiOutput.cs`)
  adds up the usage of every `message_end` with role `assistant` in Pi's stream (one per model call,
  so one per tool-call round), and `RunRecord.Using` adds each attempt's sum; a timed-out or failed
  attempt counts through `PiOutput.UsageOf`. `tokens_in` is `input + cacheRead + cacheWrite`: cache
  reads are **in** it. `cost_usd` is Pi's own estimate (`usage.cost.total`).
- `load`: `PiUsage.Load` (`src/Factory.Core/Stages/PiUsage.cs`) on the same sum,
  `fresh + 1.25 · cacheWrite + 0.1 · cacheRead + 5 · out` with `fresh = in − read − write`, minus
  `RunRecord.LoadElsewhere` (the load spent on a provider the run left at its limit).
- `duration_ms`: from the stage's `Activity` start to `Finish`, so it covers every attempt and tool call.

The event does **not** carry the cache split (`cacheRead`, `cacheWrite`: they are summed on
`PiUsage` but `StageEvent` has no field for them), the number of model calls, the number of tool calls,
the prompt's size or the ticket's size. `pr_size` (`StageEvent.PrSize`, `PrSize.Of` in
`src/Factory.Core/Stages/ReviewCard.cs`) exists, but only the merge gate writes it, on a hold
(`MergeGateRun`), never on a developer event.

### The run file (`~/.local/state/factory/runs/`)

`StageRunner.StartStream` calls `RunFiles.Start` (`src/Factory.Core/Stages/RunFiles.cs`) once per
attempt. The file is named `yyyyMMddTHHmmssfff-<product>-<issue>-<role>-a<attempt>.jsonl`; its first
line is a header of type `factory_run` with `ts`, `product`, `issue`, `role`, `model`, `attempt`,
`trace_id`, `job_id`, `started_by`, `revision`, `factory_sha` and `pi_version`. Then come Pi's JSON
lines as Pi writes them: `tool_execution_start` / `tool_execution_end` (with `toolName`) for each tool
call and a `message_end` for each message, the assistant's with `usage.input`, `cacheRead`,
`cacheWrite`, `output` and `cost.total`. It is the only record of tool calls and of usage per model
call. `RunFiles.Prune` keeps only the newest `Keep` = 100 files.

### The Langfuse generation

`StageRunner.RunAsync` opens one `model` activity per attempt with `langfuse.observation.type`
`generation` and tags it with `attempt`, `gen_ai.request.model`, `gen_ai.prompt` (masked),
`gen_ai.response.model`, `gen_ai.completion`, and, when Pi's output parsed, the attempt's summed
`gen_ai.usage.input_tokens`, `gen_ai.usage.cache_read.input_tokens`,
`gen_ai.usage.cache_creation.input_tokens`, `gen_ai.usage.output_tokens` and `gen_ai.usage.cost`.
A timed-out attempt or one where Pi exited non-zero gets an error status and **no usage tags** (the
`SetTag` calls come after `PiOutput.Parse`), so its cache split is in neither the event nor Langfuse.
The stage activity above it carries the run's metadata (role, issue, skills, revision, job_id).

### What `factory diagnose --trace` prints

`DiagnoseCommand` (`src/Factory.Cli/DiagnoseCommand.cs`) finds the last event with that `trace_id`
(`EventReader.ByTrace`) and, with the Viewer key in `~/.config/factory/langfuse-viewer.env`
(`FactoryState.LangfuseViewer`), reads the trace's observations ±2 h around the event's `ts`
(`HttpLangfuseReader.ObservationsAsync`). `LangfuseReader.Parse` keeps per observation only name,
type, level, status message, model, output (capped) and start time (`ObservationSummary`): **no
usage**. `Diagnosis.FromEvent` takes `tokens_in` and `tokens_out` from the event, and
`Diagnosis.ToMarkdown` prints repo, model, attempts, tokens in / out, trace, cause, the last answer
and the observation table. It prints **no cost, no load, no cache split and no tool-call count**, so
it can't answer this issue's question; the per-run commands below read those directly.

## Flagged runs versus typical runs

The cohort is `Detectors.CostOutliers`' (`src/Factory.Core/Friction/Detectors.cs`): the events in
`(now − 7 days, now]` (`Detectors.Find`, judge lines and tick waits left out) that are stage runs
(`IsRun`: a `model`, `actor` equal to `stage`, outcome not `budget_exceeded`) with `cost_usd` above 0
(`Spend.Cost`); once any of them has a `load` (ADR-139, from 2026-12-22), only runs with a `load`.
Grouped by stage; the median is the middle cost, or the mean of the two middle ones for an even count;
an outlier costs more than `factor` (friction.yml `cost_outlier.factor`, 3.0) × the **unrounded**
median; the text shows the median with .NET's `"0.000"` and the ratio with `"0.0"` (`CostDetail`).
#288 shows the newest 12 of the 14 outliers (`FrictionIssues.Body`, `EvidenceMax`).

**Derived from #288's own numbers:** for each flagged run, `tokens_in`, `tokens_out` and `load` (shown
rounded to the nearest thousand) bound the cache-read share. From `PiUsage.Load`,
`load = in − 0.9 · read + 0.25 · write + 5 · out`, and `write ≤ in − read`, so
`read ≥ (in + 5 · out − load) / 0.9`, taking `load` at the top of its rounding (+500). The bound holds
only when `fallback_from` is empty (`LoadElsewhere` = 0), which the snapshot command prints. It gives
the column "cache reads at least" below; the exact split is VPS-only.

| Event id | Trace | Issue | Outcome | cost_usd | Ratio | tokens_in | tokens_out | Weighted use | Minutes | Cache reads at least (if no fallback) | Cache read / write exactly | Tool calls | Prior developer runs / reviewer `changes` on the issue (round) | Ticket size (spec chars, PR +/− lines, files) |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| `01a29eba-374e-735f-add8-76443d8c2687` | `c9f42501fde9132a91ca257e0fa0b9bc` | job-radar#230 | done | $5.210 | 3.1× | 8,211,459 | 106,982 | 1,567k | 44.9 | 7.98 M (97.1 %) | not available to the developer (B) | not available to the developer (B) | not available to the developer (A) | not available to the developer (C) |
| `01a29f62-abf7-7b33-bdbb-49556774b3ba` | `c91c05c2d3dcb7fe38d3906edf28a9ed` | job-radar#246 | done | $5.807 | 3.5× | 10,738,869 | 106,596 | 1,832k | 41.1 | 10.49 M (97.7 %) | not available to the developer (B) | not available to the developer (B) | not available to the developer (A) | not available to the developer (C) |
| `01a29f97-4d99-764b-a2c5-f4552a04b5b8` | `87dd06312eaa367a18048059e5576650` | job-radar#297 | needs_human (provider error) | $6.594 | 4.0× | 16,640,419 | 64,966 | 2,279k | 41.3 | 16.32 M (98.1 %) | not available to the developer (B) | not available to the developer (B) | not available to the developer (A) | not available to the developer (C) |
| `01a29fbe-39ad-7cb7-8485-b7dc422fcb58` | `de68d5408946e10f536e659ebe58c76e` | job-radar#297 | done | $5.599 | 3.4× | 13,386,763 | 60,422 | 1,893k | 36.7 | 13.11 M (97.9 %) | not available to the developer (B) | not available to the developer (B) | not available to the developer (A) | not available to the developer (C) |
| `01a2a102-e382-7f92-99ed-15bd78c887e0` | `3783ed0b884d8542f88aed446443ac2b` | job-radar#271 | done | $6.472 | 3.9× | 12,186,730 | 120,407 | 2,061k | 46.8 | 11.92 M (97.8 %) | not available to the developer (B) | not available to the developer (B) | not available to the developer (A) | not available to the developer (C) |
| `01a2a166-14aa-7112-a306-bd9ba927147d` | `8ef3b754e670860d7f15642a487b2702` | job-radar#294 | done | $5.216 | 3.1× | 8,498,886 | 93,719 | 1,561k | 31.6 | 8.23 M (96.8 %) | not available to the developer (B) | not available to the developer (B) | not available to the developer (A) | not available to the developer (C) |
| `01a2a1b2-44bf-720b-95d6-d409448305d2` | `d0f3ff18565167506156cbe54758d1c9` | job-radar#266 | needs_human (timed out after 60 min) | $5.746 | 3.4× | 8,336,564 | 125,103 | 1,692k | 60.1 | 8.08 M (96.9 %) | not available to the developer (B) | not available to the developer (B) | not available to the developer (A) | not available to the developer (C) |
| `01a2a1f7-ac89-7335-8c82-b914f262f3f3` | `fab7669e090bd20a785f545a4d965240` | job-radar#293 | done | $5.416 | 3.2× | 10,282,226 | 81,948 | 1,692k | 30.8 | 10.00 M (97.2 %) | not available to the developer (B) | not available to the developer (B) | not available to the developer (A) | not available to the developer (C) |
| `01a2a294-a414-7002-b616-1f61c807a6c8` | `03505c98fe6e444ac173a73b54648c8e` | job-radar#301 | done | $6.358 | 3.8× | 15,349,497 | 73,947 | 2,172k | 54.5 | 15.05 M (98.1 %) | not available to the developer (B) | not available to the developer (B) | not available to the developer (A) | not available to the developer (C) |
| `01a2a2e3-c4b3-7f4d-9e5a-fde45854c849` | `6ccc35874a921edcdb59eb0278263283` | job-radar#272 | done | $5.037 | 3.0× | 9,971,776 | 74,641 | 1,599k | 58.4 | 9.72 M (97.4 %) | not available to the developer (B) | not available to the developer (B) | not available to the developer (A) | not available to the developer (C) |
| `01a2a450-a3ba-7845-a680-727323fe0059` | `9209deb31eaab95919f8bba5066b6f9f` | job-radar#364 | done | $7.572 | 4.5× | 16,191,470 | 107,847 | 2,479k | 39.1 | 15.83 M (97.8 %) | not available to the developer (B) | not available to the developer (B) | not available to the developer (A) | not available to the developer (C) |
| `01a2a84f-6c67-7100-b675-fb27b1e79fc0` | `46ae9cebaeb6c9d737dd0ac661ec5e6a` | job-radar#430 | done | $5.330 | 3.2× | 10,496,558 | 79,646 | 1,689k | 30.0 | 10.23 M (97.4 %) | not available to the developer (B) | not available to the developer (B) | not available to the developer (A) | not available to the developer (C) |
| Median of the 217 typical runs | — | — | — | not available to the developer (A) | — | not available to the developer (A) | not available to the developer (A) | not available to the developer (A) | not available to the developer (A) | — | not available to the developer (B, on the newest typical runs) | not available to the developer (B, on the newest typical runs) | not available to the developer (A) | not available to the developer (C) |

The id, trace, issue, outcome, cost, ratio, tokens, weighted use and minutes are #288's own (its
evidence table and event lines). (A) is printed by the snapshot command, (B) by the two per-run
commands, (C) by the ticket-size command, all below. The cache-read bound is the only computed column.

What #288 itself fixes: all 12 shown runs are on job-radar, 11 issues (#297 twice: a provider error,
then the rerun 42 min later); two ended in needs_human, one of them the 60-min timeout
(budgets.yml `timeouts_minutes.develop`). **If none of them fell back to another provider, at least
96.8 % of every flagged run's `tokens_in` was cache reads**, and its other input (fresh plus cache
writes) was at most 235–357 k tokens. Output (5 × `tokens_out`) is 14–37 % of each run's weighted use.
So the high `tokens_in` is a context re-read on many model calls, not one large prompt: a run with
roughly 250–350 k tokens of new context, read again from the cache on each of dozens of calls. How
many calls, and why, is what the commands below must show.

### (A) The snapshot command

Run on the VPS. It only reads `events.jsonl` (`python3 -I`, standard library only, no network, no
write, no subprocess). Everything it matches on is written into it from #288 by hand, never read
from issue text at run time: the 12 ids with their traces, minutes and costs, the repo and issue
number, the fingerprint and count, the published minute (`2026-12-25 05:17` UTC), the 231 runs and
the $1.669. It refuses to print a table it can't tie to #288's snapshot:

1. **The judge event.** `FrictionIssues.Event` writes one event per issue the judge opens or updates,
   with the judge's `now` as `ts` (the `now` `FrictionIssues.Body` prints as "as of … UTC") and
   `reason` `"<fingerprint> count <n>"`. It needs exactly one with `stage` `judge`, #288's repo and
   number, outcome `friction_opened` or `friction_updated`, `reason` `cost-outlier:developer count 14`,
   in the published minute.
2. **The cohort.** It rebuilds `Detectors.CostOutliers`' cohort for that `now`, as described above,
   and needs exactly 231 developer runs, a median that the judge would display as `1.669`, exactly 14
   runs above 3 × the unrounded median, and the newest 12 of them to be #288's ids in order, each with
   #288's trace, minute and cost. The display check copies .NET's rounding, not Python's
   (`f"{x:.15g}"` then `Decimal` `ROUND_HALF_UP`, as spike #112 established); the median rule is
   `statistics.median`, which is the same middle-or-mean-of-two rule as `Detectors.CostOutliers`.
   `ts` is parsed to 100 ns ticks with spike #112's parser, so a run one tick from a bound lands where
   `Spend.Ts` puts it.
3. Otherwise it stops with "the historical cohort could not be verified: …" and the reason (for
   example a rotated or edited log), and prints no medians.

It then prints all 14 outliers (the two #288 doesn't show are marked) and the medians of the 217
typical runs. **Prior developer runs** counts the issue's earlier developer stage runs in the whole
log; **prior reviewer `changes`** counts the reviewer verdicts `changes` before it (`stage`
`reviewer`, no `model`, as `Metrics.Decision` and spike #235 count rounds). A run with prior
developer runs and `changes` is a later review round; one with prior developer runs and no `changes`
is a rerun (a timeout, a provider error, an answer to an escalation). Last it prints the five newest
typical runs with their trace ids, for (B).

```bash
python3 -I - ~/.local/state/factory/events.jsonl <<'PY'
import json, sys, statistics, re
from decimal import Decimal, ROUND_HALF_UP
from datetime import datetime

# what #288 states, written in by hand (never read from issue text): id, trace, minute (UTC), cost as shown
FLAGGED = [
    ("01a29eba-374e-735f-add8-76443d8c2687", "c9f42501fde9132a91ca257e0fa0b9bc", "12-22 17:08", "5.210"),
    ("01a29f62-abf7-7b33-bdbb-49556774b3ba", "c91c05c2d3dcb7fe38d3906edf28a9ed", "12-22 20:12", "5.807"),
    ("01a29f97-4d99-764b-a2c5-f4552a04b5b8", "87dd06312eaa367a18048059e5576650", "12-22 21:10", "6.594"),
    ("01a29fbe-39ad-7cb7-8485-b7dc422fcb58", "de68d5408946e10f536e659ebe58c76e", "12-22 21:52", "5.599"),
    ("01a2a102-e382-7f92-99ed-15bd78c887e0", "3783ed0b884d8542f88aed446443ac2b", "12-23 03:47", "6.472"),
    ("01a2a166-14aa-7112-a306-bd9ba927147d", "8ef3b754e670860d7f15642a487b2702", "12-23 05:35", "5.216"),
    ("01a2a1b2-44bf-720b-95d6-d409448305d2", "d0f3ff18565167506156cbe54758d1c9", "12-23 06:59", "5.746"),
    ("01a2a1f7-ac89-7335-8c82-b914f262f3f3", "fab7669e090bd20a785f545a4d965240", "12-23 08:14", "5.416"),
    ("01a2a294-a414-7002-b616-1f61c807a6c8", "03505c98fe6e444ac173a73b54648c8e", "12-23 11:06", "6.358"),
    ("01a2a2e3-c4b3-7f4d-9e5a-fde45854c849", "6ccc35874a921edcdb59eb0278263283", "12-23 12:32", "5.037"),
    ("01a2a450-a3ba-7845-a680-727323fe0059", "9209deb31eaab95919f8bba5066b6f9f", "12-23 19:11", "7.572"),
    ("01a2a84f-6c67-7100-b675-fb27b1e79fc0", "46ae9cebaeb6c9d737dd0ac661ec5e6a", "12-24 13:48", "5.330"),
]
REPO, ISSUE, FINGERPRINT, COUNT = "DanielDziubecki/ai-factory", 288, "cost-outlier:developer", 14
PUBLISHED_MINUTE = "2026-12-25 05:17"   # "as of ... UTC" in #288's body
RUNS, MEDIAN_SHOWN, FACTOR, STAGE, WINDOW_DAYS = 231, "1.669", 3.0, "developer", 7   # friction.yml cost_outlier.factor 3.0

# ts as whole UTC 100 ns ticks, like Spend.Ts's DateTimeOffset (spike #112): 0-7 fractional digits, Z or +-hh:mm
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

def ts(e):
    return ticks(e.get("ts"))

def utc(t, minute=False):
    day, rest = divmod(t, TICKS_PER_DAY)
    sec, frac = divmod(rest, TICKS_PER_SECOND)
    date = datetime.fromordinal(day + 1).strftime("%Y-%m-%d")
    if minute:
        return f"{date} {sec // 3600:02d}:{sec % 3600 // 60:02d}"
    return f"{date}T{sec // 3600:02d}:{sec % 3600 // 60:02d}:{sec % 60:02d}.{frac:07d}Z"

def stop(why):
    sys.exit("the historical cohort could not be verified: " + why)

def num(e, key):
    v = e.get(key)
    return v if isinstance(v, (int, float)) and not isinstance(v, bool) else None

def cost(e):   # Spend.Cost: cost_usd above 0, else 0
    c = num(e, "cost_usd")
    return c if c is not None and c > 0 else 0

def load(e):   # ProviderBalance.LoadOf: a number >= 0, else none
    v = num(e, "load")
    return v if v is not None and v >= 0 else None

def shown(x):  # .NET x.ToString("0.000"): 15 significant digits, then half away from zero
    return str(Decimal(f"{x:.15g}").quantize(Decimal("0.001"), rounding=ROUND_HALF_UP))

events = []
with open(sys.argv[1], encoding="utf-8") as f:
    for line in f:
        try:
            e = json.loads(line)
        except ValueError:
            continue
        if isinstance(e, dict) and ts(e) is not None:
            events.append(e)

# 1. the judge event that wrote the body #288 shows (FrictionIssues.Event: ts is the judge's now)
judge = [e for e in events if e.get("stage") == "judge" and e.get("repo") == REPO and e.get("issue") == ISSUE
         and e.get("outcome") in ("friction_opened", "friction_updated")
         and e.get("reason") == f"{FINGERPRINT} count {COUNT}" and utc(ts(e), True) == PUBLISHED_MINUTE]
if len(judge) != 1:
    stop(f"{len(judge)} judge events match {REPO}#{ISSUE}, '{FINGERPRINT} count {COUNT}' at {PUBLISHED_MINUTE} UTC (need exactly 1)")
now = ts(judge[0])
start = now - WINDOW_DAYS * TICKS_PER_DAY   # Detectors.Find: from < ts <= now, tick waits and judge lines left out
print(f"judge event {judge[0].get('id')} ({judge[0].get('outcome')}); window ({utc(start)}, {utc(now)}]")

# 2. Detectors.CostOutliers: IsRun (a model, actor == stage, outcome not budget_exceeded), cost > 0; once any run
#    of any stage in the window has a load (ADR-139), only runs with a load
def is_run(e):
    return e.get("model") is not None and e.get("actor") == e.get("stage") and e.get("outcome") != "budget_exceeded"
window = [e for e in events if start < ts(e) <= now and e.get("stage") != "judge"
          and not (e.get("stage") == "tick" and e.get("outcome") == "waits")]
runs = [e for e in window if is_run(e) and cost(e) > 0]
if any(load(e) is not None for e in runs):
    runs = [e for e in runs if load(e) is not None]
cohort = [e for e in runs if e.get("stage") == STAGE]
if len(cohort) != RUNS:
    stop(f"the window holds {len(cohort)} costed {STAGE} runs, #288 reports {RUNS} (log rotated or edited?)")
median = statistics.median(cost(e) for e in cohort)   # middle value, or the mean of the two middle ones
if shown(median) != MEDIAN_SHOWN:
    stop(f"the cohort's median {median!r} displays as ${shown(median)}, not the published ${MEDIAN_SHOWN}")
outliers = sorted((e for e in cohort if cost(e) > FACTOR * median), key=ts)
if len(outliers) != COUNT:
    stop(f"the cohort has {len(outliers)} runs above {FACTOR} x the median, #288 reports {COUNT}")
newest = outliers[-len(FLAGGED):]   # FrictionIssues.Body shows the newest evidence (12 of 14)
for (i, trace, minute, usd), e in zip(FLAGGED, newest):
    if e.get("id") != i:
        stop(f"the newest outliers are not #288's 12 ids in order: found {e.get('id')} where {i} is listed")
    if e.get("trace_id") != trace or utc(ts(e), True)[5:] != minute or shown(cost(e)) != usd:
        stop(f"{i} does not match #288's trace, time or cost")
print(f"verified: {len(cohort)} runs, unrounded median {median!r} (shown as ${MEDIAN_SHOWN}), {COUNT} outliers, the newest 12 = #288's ids")

# 3. the table: flagged runs, then the medians of the typical runs (the cohort without its 14 outliers)
def prior(e):   # earlier developer runs and reviewer `changes` verdicts on the same issue, whole log (spike #235)
    same = [x for x in events if x.get("repo") == e.get("repo") and x.get("issue") == e.get("issue") and ts(x) < ts(e)]
    dev = sum(1 for x in same if x.get("stage") == STAGE and is_run(x))
    changes = sum(1 for x in same if x.get("stage") == "reviewer" and x.get("model") is None and x.get("outcome") == "changes")
    return dev, changes

def show(v):
    return "n/a" if v is None else str(v)

print("id | issue | outcome | attempt | cost_usd | ratio | tokens_in | tokens_out | load | duration_ms | fallback_from | rejected | prior developer runs | prior reviewer changes")
for e in outliers:
    dev, changes = prior(e)
    mark = "" if e in newest else " (not shown in #288)"
    print(f"{e.get('id')}{mark} | {e.get('repo')}#{e.get('issue')} | {e.get('outcome')} | {show(e.get('attempt'))} | {cost(e):.3f} | "
          f"{cost(e) / median:.2f} | {show(num(e, 'tokens_in'))} | {show(num(e, 'tokens_out'))} | {show(load(e))} | "
          f"{show(num(e, 'duration_ms'))} | {e.get('fallback_from') or '-'} | {'yes' if e.get('rejected') else 'no'} | {dev} | {changes}")

typical = [e for e in cohort if e not in outliers]
def med(values):
    values = [v for v in values if v is not None]
    if not values:
        return "n/a"
    m = statistics.median(values)
    return str(int(m)) if float(m).is_integer() else f"{m:.3f}"
print(f"median of the {len(typical)} typical runs | - | - | - | {med(cost(e) for e in typical)} | - | "
      f"{med(num(e, 'tokens_in') for e in typical)} | {med(num(e, 'tokens_out') for e in typical)} | {med(load(e) for e in typical)} | "
      f"{med(num(e, 'duration_ms') for e in typical)} | - | - | {med(prior(e)[0] for e in typical)} | {med(prior(e)[1] for e in typical)}")
print("newest typical runs (trace ids for the run-file and Langfuse commands):")
for e in sorted(typical, key=ts)[-5:]:
    print(f"  {e.get('id')} | {e.get('repo')}#{e.get('issue')} | {cost(e):.3f} | trace {e.get('trace_id') or 'none'}")
PY
```

#### Checked on synthetic logs

The generator below writes a log that matches #288's snapshot: the judge event (`friction_updated`,
`2026-12-25T05:17:12.3456789Z`), an earlier `count 13` judge event, the 12 flagged runs with #288's
ids, traces, costs, tokens, loads and minutes, two older outliers at $5.50, 217 typical runs whose
costs run from 1.324 to 1.972 in steps of 0.003 (so the 116th of the 231 is 1.669), a reviewer
`changes` on job-radar#297 between its two runs, and lines that must be left out (before the window,
after the judge, `budget_exceeded`, no `load`, zero cost, a `system` actor, a tick wait, a line that
isn't JSON). Its argument picks a variant.

```bash
VARIANT=baseline   # or count-changed, median-shown, id-missing, judge-missing, judge-doubled
python3 -I - "$VARIANT" > /tmp/events-288.jsonl <<'PY'
import json, sys
# synthetic events.jsonl matching #288's snapshot; argv[1] = variant
variant = sys.argv[1] if len(sys.argv) > 1 else "baseline"
FLAGGED = [  # id, trace, ts, cost, tokens_in, tokens_out, load, minutes, issue, outcome
    ("01a29eba-374e-735f-add8-76443d8c2687", "c9f42501fde9132a91ca257e0fa0b9bc", "2026-12-22T17:08:30Z", 5.210, 8211459, 106982, 1567000, 44.9, 230, "done"),
    ("01a29f62-abf7-7b33-bdbb-49556774b3ba", "c91c05c2d3dcb7fe38d3906edf28a9ed", "2026-12-22T20:12:30Z", 5.807, 10738869, 106596, 1832000, 41.1, 246, "done"),
    ("01a29f97-4d99-764b-a2c5-f4552a04b5b8", "87dd06312eaa367a18048059e5576650", "2026-12-22T21:10:30Z", 6.594, 16640419, 64966, 2279000, 41.3, 297, "needs_human"),
    ("01a29fbe-39ad-7cb7-8485-b7dc422fcb58", "de68d5408946e10f536e659ebe58c76e", "2026-12-22T21:52:30Z", 5.599, 13386763, 60422, 1893000, 36.7, 297, "done"),
    ("01a2a102-e382-7f92-99ed-15bd78c887e0", "3783ed0b884d8542f88aed446443ac2b", "2026-12-23T03:47:30Z", 6.472, 12186730, 120407, 2061000, 46.8, 271, "done"),
    ("01a2a166-14aa-7112-a306-bd9ba927147d", "8ef3b754e670860d7f15642a487b2702", "2026-12-23T05:35:30Z", 5.216, 8498886, 93719, 1561000, 31.6, 294, "done"),
    ("01a2a1b2-44bf-720b-95d6-d409448305d2", "d0f3ff18565167506156cbe54758d1c9", "2026-12-23T06:59:30Z", 5.746, 8336564, 125103, 1692000, 60.1, 266, "needs_human"),
    ("01a2a1f7-ac89-7335-8c82-b914f262f3f3", "fab7669e090bd20a785f545a4d965240", "2026-12-23T08:14:30Z", 5.416, 10282226, 81948, 1692000, 30.8, 293, "done"),
    ("01a2a294-a414-7002-b616-1f61c807a6c8", "03505c98fe6e444ac173a73b54648c8e", "2026-12-23T11:06:30Z", 6.358, 15349497, 73947, 2172000, 54.5, 301, "done"),
    ("01a2a2e3-c4b3-7f4d-9e5a-fde45854c849", "6ccc35874a921edcdb59eb0278263283", "2026-12-23T12:32:30Z", 5.037, 9971776, 74641, 1599000, 58.4, 272, "done"),
    ("01a2a450-a3ba-7845-a680-727323fe0059", "9209deb31eaab95919f8bba5066b6f9f", "2026-12-23T19:11:30Z", 7.572, 16191470, 107847, 2479000, 39.1, 364, "done"),
    ("01a2a84f-6c67-7100-b675-fb27b1e79fc0", "46ae9cebaeb6c9d737dd0ac661ec5e6a", "2026-12-24T13:48:30Z", 5.330, 10496558, 79646, 1689000, 30.0, 430, "done"),
]
R = "DanielDziubecki/job-radar"
def run(i, t, c, issue, outcome="done", trace=None, tin=3000000, tout=30000, ld=500000, ms=900000, **kw):
    e = {"id": i, "ts": t, "repo": R, "issue": issue, "stage": "developer", "actor": "developer", "model": "claude-code/m",
         "outcome": outcome, "attempt": 1, "tokens_in": tin, "tokens_out": tout, "cost_usd": c, "load": ld, "duration_ms": ms}
    if trace: e["trace_id"] = trace
    e.update(kw)
    return e
out = []
judge = {"id": "judge-288", "ts": "2026-12-25T05:17:12.3456789Z", "repo": "DanielDziubecki/ai-factory", "issue": 288,
         "stage": "judge", "actor": "judge", "outcome": "friction_updated", "reason": "cost-outlier:developer count 14"}
if variant != "judge-missing":
    out.append(judge)
if variant == "judge-doubled":
    out.append(dict(judge, id="judge-288-b", ts="2026-12-25T05:17:40Z"))
out.append(dict(judge, id="judge-288-count13", ts="2026-12-24T05:17:00Z", reason="cost-outlier:developer count 13"))
# two older outliers #288 counts but doesn't show
out.append(run("older-outlier-1", "2026-12-20T10:00:00Z", 5.5, 200, trace="t-old1"))
out.append(run("older-outlier-2", "2026-12-21T10:00:00Z", 5.5, 201, trace="t-old2"))
for i, (eid, tr, t, c, tin, tout, ld, mins, issue, oc) in enumerate(FLAGGED):
    if variant == "id-missing" and i == 5:
        eid = "01a2a166-0000-0000-0000-000000000000"
    out.append(run(eid, t, c, issue, oc, tr, tin, tout, ld, int(mins * 60000)))
# 217 typical runs: costs 1.324 ... 1.972 in steps of 0.003, the 116th of the 231 is 1.669
n = 216 if variant == "count-changed" else 217
shift = 0.001 if variant == "median-shown" else 0.0
for k in range(n):
    day, minute = 18 + k % 7, 6 * 60 + (k * 7) % (17 * 60)
    out.append(run(f"typical-{k:03d}", f"2026-12-{day:02d}T{minute // 60:02d}:{minute % 60:02d}:00Z",
                   round(1.669 + (k - 115) * 0.003 + shift, 6), 1000 + k, trace=f"t-typical-{k:03d}",
                   tin=2000000 + k * 1000, tout=40000, ld=400000, ms=1200000))
# a prior developer run and a reviewer `changes` on job-radar#297 before the flagged 21:52 run: other than the 21:10 one
out.append({"id": "rev-297", "ts": "2026-12-22T21:30:00Z", "repo": R, "issue": 297, "stage": "reviewer", "actor": "reviewer", "outcome": "changes"})
# left out: before the window, after the judge, budget_exceeded, no load (ADR-139), zero cost, system actor, a tick wait
out.append(run("before-window", "2026-12-18T05:00:00Z", 9.0, 900))
out.append(run("after-judge", "2026-12-25T06:00:00Z", 9.0, 901))
out.append(run("budget", "2026-12-20T12:00:00Z", 9.0, 902, outcome="budget_exceeded"))
noload = run("no-load", "2026-12-20T12:00:00Z", 9.0, 903); del noload["load"]; out.append(noload)
out.append(run("zero-cost", "2026-12-20T12:00:00Z", 0, 904))
out.append(run("system", "2026-12-20T12:00:00Z", 9.0, 905, actor="system"))
out.append({"id": "wait", "ts": "2026-12-20T12:00:00Z", "stage": "tick", "actor": "tick", "outcome": "waits", "model": "x", "cost_usd": 9.0, "load": 1})
for e in out:
    print(json.dumps(e))
print("not json at all")
PY
```

On the baseline the command prints exactly:

```
judge event judge-288 (friction_updated); window (2026-12-18T05:17:12.3456789Z, 2026-12-25T05:17:12.3456789Z]
verified: 231 runs, unrounded median 1.669 (shown as $1.669), 14 outliers, the newest 12 = #288's ids
id | issue | outcome | attempt | cost_usd | ratio | tokens_in | tokens_out | load | duration_ms | fallback_from | rejected | prior developer runs | prior reviewer changes
older-outlier-1 (not shown in #288) | DanielDziubecki/job-radar#200 | done | 1 | 5.500 | 3.30 | 3000000 | 30000 | 500000 | 900000 | - | no | 0 | 0
older-outlier-2 (not shown in #288) | DanielDziubecki/job-radar#201 | done | 1 | 5.500 | 3.30 | 3000000 | 30000 | 500000 | 900000 | - | no | 0 | 0
01a29eba-374e-735f-add8-76443d8c2687 | DanielDziubecki/job-radar#230 | done | 1 | 5.210 | 3.12 | 8211459 | 106982 | 1567000 | 2694000 | - | no | 0 | 0
01a29f62-abf7-7b33-bdbb-49556774b3ba | DanielDziubecki/job-radar#246 | done | 1 | 5.807 | 3.48 | 10738869 | 106596 | 1832000 | 2466000 | - | no | 0 | 0
01a29f97-4d99-764b-a2c5-f4552a04b5b8 | DanielDziubecki/job-radar#297 | needs_human | 1 | 6.594 | 3.95 | 16640419 | 64966 | 2279000 | 2478000 | - | no | 0 | 0
01a29fbe-39ad-7cb7-8485-b7dc422fcb58 | DanielDziubecki/job-radar#297 | done | 1 | 5.599 | 3.35 | 13386763 | 60422 | 1893000 | 2202000 | - | no | 1 | 1
01a2a102-e382-7f92-99ed-15bd78c887e0 | DanielDziubecki/job-radar#271 | done | 1 | 6.472 | 3.88 | 12186730 | 120407 | 2061000 | 2808000 | - | no | 0 | 0
01a2a166-14aa-7112-a306-bd9ba927147d | DanielDziubecki/job-radar#294 | done | 1 | 5.216 | 3.13 | 8498886 | 93719 | 1561000 | 1896000 | - | no | 0 | 0
01a2a1b2-44bf-720b-95d6-d409448305d2 | DanielDziubecki/job-radar#266 | needs_human | 1 | 5.746 | 3.44 | 8336564 | 125103 | 1692000 | 3606000 | - | no | 0 | 0
01a2a1f7-ac89-7335-8c82-b914f262f3f3 | DanielDziubecki/job-radar#293 | done | 1 | 5.416 | 3.25 | 10282226 | 81948 | 1692000 | 1848000 | - | no | 0 | 0
01a2a294-a414-7002-b616-1f61c807a6c8 | DanielDziubecki/job-radar#301 | done | 1 | 6.358 | 3.81 | 15349497 | 73947 | 2172000 | 3270000 | - | no | 0 | 0
01a2a2e3-c4b3-7f4d-9e5a-fde45854c849 | DanielDziubecki/job-radar#272 | done | 1 | 5.037 | 3.02 | 9971776 | 74641 | 1599000 | 3504000 | - | no | 0 | 0
01a2a450-a3ba-7845-a680-727323fe0059 | DanielDziubecki/job-radar#364 | done | 1 | 7.572 | 4.54 | 16191470 | 107847 | 2479000 | 2346000 | - | no | 0 | 0
01a2a84f-6c67-7100-b675-fb27b1e79fc0 | DanielDziubecki/job-radar#430 | done | 1 | 5.330 | 3.19 | 10496558 | 79646 | 1689000 | 1800000 | - | no | 0 | 0
median of the 217 typical runs | - | - | - | 1.648 | - | 2108000 | 40000 | 400000 | 1200000 | - | - | 0 | 0
newest typical runs (trace ids for the run-file and Langfuse commands):
  typical-111 | DanielDziubecki/job-radar#1111 | 1.657 | trace t-typical-111
  typical-118 | DanielDziubecki/job-radar#1118 | 1.678 | trace t-typical-118
  typical-125 | DanielDziubecki/job-radar#1125 | 1.699 | trace t-typical-125
  typical-132 | DanielDziubecki/job-radar#1132 | 1.720 | trace t-typical-132
  typical-139 | DanielDziubecki/job-radar#1139 | 1.741 | trace t-typical-139
```

Each variant prints the window line (except the two judge variants) and then exactly one stop line:

| Variant | Change | Stop line |
| --- | --- | --- |
| `count-changed` | one typical run fewer (230) | `the historical cohort could not be verified: the window holds 230 costed developer runs, #288 reports 231 (log rotated or edited?)` |
| `median-shown` | every typical cost + 0.001 | `the historical cohort could not be verified: the cohort's median 1.67 displays as $1.670, not the published $1.669` |
| `id-missing` | the flagged `01a2a166-…` run has another id | `the historical cohort could not be verified: the newest outliers are not #288's 12 ids in order: found 01a2a166-0000-0000-0000-000000000000 where 01a2a166-14aa-7112-a306-bd9ba927147d is listed` |
| `judge-missing` | no count-14 judge event | `the historical cohort could not be verified: 0 judge events match DanielDziubecki/ai-factory#288, 'cost-outlier:developer count 14' at 2026-12-25 05:17 UTC (need exactly 1)` |
| `judge-doubled` | a second one at 05:17:40 | the same with `2 judge events match` |

### (B) The per-run commands: tool calls and cache split

Both take a trace id (from #288's table, or from the snapshot's newest typical runs) and only read.

**From the run file.** It reads only the files in the runs directory (no write, no subprocess, no
network) and picks those whose header has the trace (one per attempt). Per attempt it prints the
tool calls (`tool_execution_start` lines), the model calls (assistant `message_end` lines), the
summed fresh input, cache read, cache write, output and cost, and the five most used tools. No
message text is printed. Without a matching file it prints that the values are unavailable and exits 1.

```bash
python3 -I - ~/.local/state/factory/runs <trace> <<'PY'
import json, os, sys, glob

# argv: the runs directory, then the trace id; reads only, prints per attempt
runs, trace = sys.argv[1], sys.argv[2]
files = []
for path in sorted(glob.glob(os.path.join(runs, "*.jsonl"))):
    try:
        with open(path, encoding="utf-8") as f:
            head = json.loads(f.readline() or "null")
    except (OSError, ValueError):
        continue
    if isinstance(head, dict) and head.get("type") == "factory_run" and head.get("trace_id") == trace:
        files.append((path, head))
if not files:
    sys.exit(f"tool calls and cache split for trace {trace}: unavailable, no run file with this trace in {runs} "
             f"(RunFiles keeps the newest 100)")

def n(u, k):
    v = u.get(k) if isinstance(u, dict) else None
    return v if isinstance(v, (int, float)) and not isinstance(v, bool) else 0

print("file | attempt | tool calls | model calls | fresh input | cache read | cache write | output | cost | top tools")
for path, head in files:
    tools, calls, fresh, read, write, out, cost = {}, 0, 0, 0, 0, 0, 0.0
    with open(path, encoding="utf-8") as f:
        next(f)
        for line in f:
            try:
                e = json.loads(line)
            except ValueError:
                continue
            if not isinstance(e, dict):
                continue
            if e.get("type") == "tool_execution_start":
                name = e.get("toolName") if isinstance(e.get("toolName"), str) else "tool"
                tools[name] = tools.get(name, 0) + 1
            m = e.get("message")
            if e.get("type") == "message_end" and isinstance(m, dict) and m.get("role") == "assistant":
                u = m.get("usage")   # PiOutput.Parse sums these over every assistant message (ADR-139)
                calls += 1
                fresh, read, write, out = fresh + n(u, "input"), read + n(u, "cacheRead"), write + n(u, "cacheWrite"), out + n(u, "output")
                cost += n(u.get("cost") if isinstance(u, dict) else None, "total")
    top = ", ".join(f"{k} {v}" for k, v in sorted(tools.items(), key=lambda kv: (-kv[1], kv[0]))[:5]) or "-"
    print(f"{os.path.basename(path)} | {head.get('attempt')} | {sum(tools.values())} | {calls} | {fresh} | {read} | {write} | {out} | {cost:.3f} | {top}")
PY
```

Checked on a synthetic run file `20261224T131830000-job-radar-430-developer-a1.jsonl`: the header
(trace `46ae9ceb…`, attempt 1), a `session` and an `agent_start` line, a user `message_end`, three
assistant `message_end` lines with usage (input 2 / 1 / 1, cacheRead 0 / 40000 / 42000, cacheWrite
40000 / 2000 / 500, output 300 / 200 / 500, cost 0.26 / 0.04 / 0.05), tool starts `read`, then `bash`
and `read`, an `agent_end` and a line that isn't JSON. With trace `46ae9cebaeb6c9d737dd0ac661ec5e6a`:

```
file | attempt | tool calls | model calls | fresh input | cache read | cache write | output | cost | top tools
20261224T131830000-job-radar-430-developer-a1.jsonl | 1 | 3 | 3 | 4 | 82000 | 42500 | 1000 | 0.350 | read 2, bash 1
```

With a trace that has no file, or a directory that doesn't exist (exit 1):

```
tool calls and cache split for trace c9f42501fde9132a91ca257e0fa0b9bc: unavailable, no run file with this trace in /nonexistent (RunFiles keeps the newest 100)
```

**From Langfuse.** For a run whose file is gone. It makes one HTTP GET to
`/api/public/v2/observations` (the endpoint `HttpLangfuseReader` uses, ±2 h around the event's `ts`)
with the Viewer key, which it reads at run time from the file `factory diagnose` uses
(`FACTORY_LANGFUSE_VIEWER_ENV`, else `~/.config/factory/langfuse-viewer.env`). It never prints the
key and writes nothing; type nothing secret on the command line. Per generation (one per attempt) it
prints the start time, name, level and every usage value Langfuse kept (`usageDetails`, and the
`gen_ai.usage.*` and `attempt` tags if Langfuse returns them under `metadata`). A missing or
incomplete key file, an HTTP error, an unreachable host or a trace without generations prints that
the cache split is unavailable and exits 1. Whether Langfuse maps
`gen_ai.usage.cache_read.input_tokens` into `usageDetails` or keeps it in `metadata` is not known
from the code; the command prints whichever it finds. Pass the event's `ts` as the second argument.

```bash
python3 -I - <trace> <event ts> <<'PY'
import base64, json, os, sys, urllib.error, urllib.parse, urllib.request
from datetime import datetime, timedelta, timezone

# argv: trace id, the run's event ts (ISO, UTC). One GET to Langfuse's public API with the Viewer key, read at run
# time from the file `factory diagnose` uses; the key is never printed.
trace, at = sys.argv[1], sys.argv[2]
path = os.environ.get("FACTORY_LANGFUSE_VIEWER_ENV") or os.path.expanduser("~/.config/factory/langfuse-viewer.env")

def unavailable(why):
    sys.exit(f"cache split for trace {trace}: unavailable, {why}")

values = {}
try:
    with open(path, encoding="utf-8") as f:
        for raw in f:
            line = raw.strip()
            if line and not line.startswith("#") and "=" in line:
                k, v = line.split("=", 1)
                values[k.strip()] = v.strip().strip('"')
except OSError:
    unavailable(f"no readable Viewer key file at {path} (docs/SETUP.md)")
pk, sk = values.get("LANGFUSE_PUBLIC_KEY"), values.get("LANGFUSE_SECRET_KEY")
if not pk or not sk:
    unavailable(f"{path} has no LANGFUSE_PUBLIC_KEY and LANGFUSE_SECRET_KEY")
host = values.get("LANGFUSE_HOST", "https://cloud.langfuse.com").rstrip("/")
try:   # the event's ts in UTC (StageRunner writes GetUtcNow); seconds are enough for the +-2 h search
    t = datetime.strptime(at[:19], "%Y-%m-%dT%H:%M:%S").replace(tzinfo=timezone.utc)
except ValueError:
    unavailable(f"the event time {at!r} doesn't parse")
query = urllib.parse.urlencode({"traceId": trace, "fromStartTime": (t - timedelta(hours=2)).isoformat(),
                                "toStartTime": (t + timedelta(hours=2)).isoformat(),
                                "fields": "core,basic,usage,metadata", "limit": "100"})
request = urllib.request.Request(f"{host}/api/public/v2/observations?{query}", method="GET",
                                 headers={"Authorization": "Basic " + base64.b64encode(f"{pk}:{sk}".encode()).decode()})
try:
    with urllib.request.urlopen(request, timeout=30) as response:
        body = json.load(response)
except urllib.error.HTTPError as e:
    unavailable(f"Langfuse answered HTTP {e.code}")
except (urllib.error.URLError, OSError, ValueError) as e:
    unavailable(f"Langfuse could not be read ({type(e).__name__})")

data = body.get("data") if isinstance(body, dict) else None
gens = [o for o in data or [] if isinstance(o, dict) and str(o.get("type", "")).upper() == "GENERATION"]
if not gens:
    unavailable("Langfuse holds no generation for it (the trace may be older than its retention)")

def usage(o):   # every numeric usage key Langfuse kept, from usageDetails or the gen_ai.usage.* tags in metadata
    found = {}
    for k, v in (o.get("usageDetails") or {}).items() if isinstance(o.get("usageDetails"), dict) else []:
        if isinstance(v, (int, float)) and not isinstance(v, bool):
            found[k] = v
    meta = o.get("metadata")
    attrs = meta.get("attributes") if isinstance(meta, dict) and isinstance(meta.get("attributes"), dict) else meta
    for k, v in (attrs or {}).items() if isinstance(attrs, dict) else []:
        if str(k).startswith("gen_ai.usage.") or k == "attempt":
            found[k] = v
    return found

for o in sorted(gens, key=lambda o: str(o.get("startTime"))):
    u = usage(o)
    shown = ", ".join(f"{k}={u[k]}" for k in sorted(u)) or "no usage recorded"
    print(f"{o.get('startTime')} | {o.get('name')} | {o.get('level')} | {shown}")
PY
```

Checked against a local HTTP server serving a canned answer (one span, one generation with
`usageDetails` `{input: 1200, output: 79646, cache_read_input_tokens: 9800000}` and metadata
attributes `attempt` 1 and the two cache tags):

```
2026-12-24T13:18:31Z | model | DEFAULT | attempt=1, cache_read_input_tokens=9800000, gen_ai.usage.cache_creation.input_tokens=695358, gen_ai.usage.cache_read.input_tokens=9800000, input=1200, output=79646
```

and, each exiting 1, with no key file, an unreachable host and an empty `data`:

```
cache split for trace 46ae9cebaeb6c9d737dd0ac661ec5e6a: unavailable, no readable Viewer key file at missing.env (docs/SETUP.md)
cache split for trace 46ae9cebaeb6c9d737dd0ac661ec5e6a: unavailable, Langfuse could not be read (URLError)
cache split for trace 46ae9cebaeb6c9d737dd0ac661ec5e6a: unavailable, Langfuse holds no generation for it (the trace may be older than its retention)
```

### (C) Ticket size

Ticket size is the length of the issue's latest `## Spec` comment and the PR's final changed lines
and files; `pr_size` is never on a developer event, so it isn't used. Both are read with `gh`'s own
`--jq`, which prints only numbers: no issue text reaches the shell. Run per issue number `N` of the
table (and of a few typical runs, from the snapshot's issue column). The PR's size is the **final**
one, after every round, not the size the flagged run saw. These were not run by the developer, who
has no GitHub access.

```bash
N=430   # an issue number from the table
gh issue view "$N" --repo DanielDziubecki/job-radar --json comments \
  --jq '[.comments[] | select(.body | startswith("## Spec")) | .body | length] | last // "no spec comment"'
gh pr list --repo DanielDziubecki/job-radar --state all --limit 1000 \
  --json number,headRefName,additions,deletions,changedFiles \
  --jq ".[] | select(.headRefName | startswith(\"factory/$N-\")) | [.number, .additions, .deletions, .changedFiles] | @tsv"
```

To run the snapshot command on the synthetic log, give it `/tmp/events-288.jsonl` in place of
`~/.local/state/factory/events.jsonl`.

## Hypotheses

These are hypotheses, not findings. For each: the pattern of recorded values that would fit, and
whether the records available can decide it. "Typical" means the medians (A) prints, and (B) run on
the newest typical runs.

1. **A large ticket** (a long spec, many acceptance criteria, a big change to make).
   Fits: a long spec and a large final PR (C) for the flagged issues against typical ones; more
   cache writes (new context: files read, diffs) per run (B); duration and output tokens high too.
   **Decidable** with (C) for every issue, flagged and typical, since GitHub keeps both. The final PR
   size is an upper bound of what the flagged run wrote, not its own size.
2. **A late review round re-sending the PR** (a later round rebuilds the change and carries the
   review and earlier notes in its input).
   Fits: prior developer runs and reviewer `changes` above 0 on the flagged rows (A), against a median
   of 0 for typical runs; a larger first-call cache write (B). **Decidable** for the round from
   events.jsonl alone (A). #297's second run is a rerun after a provider error, and should show
   prior developer runs 1 with or without `changes`; a rerun is not a review round.
3. **Many tool calls re-reading context.** Every model call re-sends the whole conversation so far,
   so input grows with the square of the number of calls. The cache-read bound above (≥ 96.8 % of
   `tokens_in` on every flagged run) fits this best: several hundred thousand tokens of context, read
   from the cache again on each of many calls.
   Fits: many more tool and model calls per run than typical runs (B), with the cache-read sum
   dominating and the per-call cache write small. **Decidable only from a run file** (B, from
   the run file): Langfuse has the cache split per attempt but no call count. For the flagged runs the
   files are probably gone, so it is decidable only on runs still kept.
4. **A cache miss** (the prompt cache expired or wasn't used, so input that should have been a cheap
   read was a dear write or fresh input).
   Fits: a high cache-write or fresh share of `tokens_in`. **Already weighs against it** for all 12:
   with no fallback, at most 3.2 % of each run's `tokens_in` was not a cache read. **Decidable
   exactly** with (B) per attempt, from the run file or Langfuse, and (A) shows whether any run fell
   back (`fallback_from`), which voids the bound for that run.
5. **A timeout or provider error raising the cost** (the attempt's usage counts though no answer came,
   ADR-139, and the issue's next run starts from scratch).
   Fits: `needs_human` outcomes with a timeout or provider error, and the rerun on the same issue also
   flagged. #288 shows two such runs: `01a2a1b2-…` timed out at 60 min, and `01a29f97-…` stopped on a
   provider error before its rerun `01a29fbe-…`, also flagged. **Decidable** from events.jsonl (A:
   outcome, attempt, `rejected`, prior developer runs). It explains at most 2 of 12; 10 ended `done`.
   A `rejected` answer (a schema retry, which re-sends the prompt) shows in the `rejected` column.

## Recommendation

**Record more first, then make exactly one change by the rule below.** The data available here can't
choose between hypotheses 1, 2 and 3; it already weighs against 4 and leaves 5 as at most 2 of 12. So
the one recommended change is: **before changing any prompt, context or threshold, Daniel runs (A) now
(the window ends at the judge's minute, so later runs don't change it, but a rotated log would), and
(B) on the newest developer runs whose run files are still kept, flagged by the judge's later runs
and typical alike, at least three of each.** The run files are pruned at 100, so this is time-bound:
an expensive run is diagnosable only for a day or two.

What would confirm or refute each follow-on, with one change for each outcome:

- Flagged runs make **many more tool and model calls** than typical ones (B) on tickets of similar
  size (C) and round (A): hypothesis 3. The change is a **prompt** change in
  `factory/prompts/developer.md` (read what a file needs, keep check output in a file and read it with
  `grep`, stop re-reading files) — the prompt already says part of this, so the run files would show
  which re-reading habit costs most.
- Flagged runs are on **larger tickets** (C) or **later rounds** (A), with tool calls in proportion:
  hypotheses 1 or 2. The cost is the work's own size; the change is a **threshold** change (accept
  the cost, or compare developer runs by round in friction.yml) rather than a prompt one.
- Neither pattern shows: the record can't explain the cost, and the proposal below (a tool-call
  count on the event) is what to do first.

Daniel makes whichever change follows: `factory/**` (prompts, friction.yml, budgets.yml) is his, and
this ticket changes none of it.

## Follow-ups

Ideas noticed here, not recommendations of this spike:

- **`factory diagnose` shows cost, load and the cache split per attempt.** `LangfuseReader.Parse`
  drops the usage `StageRunner` tags on each generation, and `Diagnosis.ToMarkdown` prints only tokens
  in / out, so the command a cost-outlier issue points to can't answer its question.
- **Record the tool-call and model-call count on each stage event.** Run files are pruned at 100, so
  days later nothing says how many calls an expensive run made. It needs `event.schema.json`
  (`factory/**`), so it is Daniel's.
- **Record the cache split on the event.** `RunRecord.Used` already sums `cacheRead` and
  `cacheWrite`; `StageEvent` has no field for them, so the bound above is the best the log can give.

This ticket changed no prompt, budget, threshold or code.
