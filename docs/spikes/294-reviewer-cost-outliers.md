# Spike #294: what drove reviewer cost outliers?

**Finding:** the December 26 snapshot establishes expensive runs, not what made them expensive.
No VPS event log, private Pi run files, or Langfuse observations were available to this investigation.
No control or first-call measurement below is inferred from the snapshot. #280 added the numbers
in the evidence lines (`Detectors.CostDetail`); it did not change reviewer execution.

## What the snapshot establishes

At **2026-12-26 05:17 UTC** the judge displayed a **$0.556 median over 225 reviewer runs**.
The seven-day window had **22** reviewer outliers; the body shows the **last 12**, oldest first,
including **three reported timeouts** (#369, #354 and #421 in job-radar; all displayed as 15.1 min
elapsed with a configured 15 min Pi timeout). **7** is the recurrence *after #280 closed*, not the
number of outliers or displayed rows. The 12 must not be used to estimate the proportion that
would time out or the share due to any cause. `FrictionIssues.Plan` counts `Ts > ClosedAt` for a
new issue after a close, but `Body` uses the full finding for the evidence and its explanation.

Use these two displayed samples whether or not a control can be recovered. The totals are as
published, not first-call measurements. #421 is the most expensive displayed timeout; #272
provides a completed sample from the factory's own repo.

| Sample | Costed event / trace | Outcome | Estimated cost | Elapsed | Cumulative input / output | Weighted use |
| --- | --- | --- | ---: | ---: | ---: | ---: |
| ai-factory#272 | `01a2a4a0-1137-732f-826c-5158f54cdbb3` / `3037d35f17ea2cca158073ce0f2cfe0c` | done | $3.052 | 9.7 min | 10,484,591 / 55,770 | 1,448k |
| job-radar#421 | `01a2a7f5-065d-7124-8fd1-05f1668eace8` / `166dd7ebe85bdb6a770b319ae11a8553` | needs_human (timeout) | $4.770 | 15.1 min | 19,106,702 / 50,030 | 2,297k |

## What can explain the excess?

| Hypothesis | Finding now | Evidence and what would change the finding |
| --- | --- | --- |
| Larger starting input | **Undetermined** | `StageCommand` reads the ticket/body and selected comments, plan, optional milestone, guides/index and file list. `PullRequests.Inputs` adds the PR title/body, comments and capped diff. `ReviewRounds.Inputs` can add a round note and a second independently capped diff since the previous review (80,000 characters per diff before a truncation notice). `StageRunner.RunAsync` adds the common and role prompts, applicable rules and skills, timeout note and schema. These are plausible sources, not measurements for either sample. Compare verified initial captured text sizes and first reported call input for each pair, in separate units. |
| Repeated tools or growing model context | **Undetermined** | The snapshot's cumulative input is high, but `PiOutput.Parse` sums every assistant `message_end` with usage, including reused cached input. The totals do not say how many calls were made or why the context was large. Compare observed assistant completions, tool starts, repeated names and identical argument sets within each invocation, and first/peak/last reported input. A growing series plus repeated starts supports this hypothesis for that sample, not that every repeated call was avoidable. |
| Output retries or provider fallback | **Undetermined** | `StageRunner.RunAsync` appends a repair note after invalid output and can rerun Pi. Usage-limit fallback can start a different invocation with the **same attempt number**. Counts in #294 neither confirm nor exclude either. Check the original event's `attempt`, `rejected` and `fallback_from`, the trace-matched headers and available diagnosis observations. Presence establishes that a path was taken; assess whether it contributed materially using reported usage by invocation, not the number of attempts alone. |

Sources: [`StageCommand`](../../src/Factory.Cli/StageCommand.cs), [`PullRequests`, `ReviewRounds`, `ReviewRun`](../../src/Factory.Core/Stages/Review.cs),
[`StageRunner.RunAsync` / `Finish`](../../src/Factory.Core/Stages/StageRunner.cs), [`PiOutput.Parse`](../../src/Factory.Core/Stages/PiOutput.cs),
[`PiUsage`](../../src/Factory.Core/Stages/PiUsage.cs) and [ADR-139](../decisions/ADR-139-count-every-model-call.md).
`Finish` records cumulative Pi-estimated cost and tokens across invocations, including a rejected
answer or attempts on a provider that was left. Weighted load (fresh input + 1.25 × cache write +
0.1 × cache read + 5 × output) covers **only the final provider after fallback**. On timeout, usage
is taken from reported messages in stdout; unfinished messages without a usage report are omitted.
Elapsed time is measured around the stage span, not as the sum of provider request times.

**Next step:** recover just the two pairs below. For each hypothesis, mark each pair **supported**
when comparable measurements show the proposed difference, **mixed** when measurements disagree
or the two pairs show different patterns, and **undetermined** where comparable evidence is missing
or insufficient. Cite event/trace IDs and the measurements, noting coverage and repo/model/outcome
mismatches. If early input is comparable but the outlier accumulates more calls or context, inspect
that run's repeated activity locally before considering a change. If only totals remain, keep the
cause open and use the same read-only comparison on the next retained case; do not change a brake
or rerun a reviewer on the strength of these totals.

## Reproduce locally on the VPS (read-only)

### 1. Verify the cohort and compare retained streams

Use the executor's existing read access. The example uses its default state directory; if the
installation uses a different one, supply the existing local paths to `events.jsonl` and `runs`
without printing environment contents. Use one retained log in original append order; do not
silently mix overlapping backups. Optionally replace the third argument (`''`) with #280's exact
close timestamp from an already authorized record. Without it, the procedure checks the recurrence
count in the judge record but does not independently recompute it. A merge time is not a close time.

The unique judge event for #294 in the published UTC minute carries `FrictionIssues.Event`'s exact
`now`; use `(now − 7 days, now]`, including submicrosecond ticks. As in
[`Detectors.Find` / `CostOutliers`](../../src/Factory.Core/Friction/Detectors.cs), drop waits and
judge rows, then take positive numeric cost, JSON scalar model, same actor as stage, and not
`budget_exceeded`. If **any eligible row across all stages** has nonnegative numeric `load`, drop
all eligible rows without it (zero load counts); only then group by stage. Keep the 6-run minimum
and strict `cost > 3 × median` using the unrounded median. Compare the displayed median, total
outliers, newest 12 ordered rows and their published numbers to #294 before selecting controls.
Timestamp ties in evidence keep original append order. This mirrors timestamps emitted by the
factory, not arbitrary human date formats. The display rounding follows the method in [spike #112](112-issue-chat-cost-outliers.md).

For each sample, choose from the verified cohort's non-outliers in this order: same repo and same
model, same repo, same model, neither. Within a tier take closest USD cost to the unrounded
cohort median, then earliest timestamp, then lexicographically smallest event ID. A control may
serve both pairs. Report repo/model agreement even if unknown, and keep both outcomes visible:
the matching rule does not require the control to time out. This is diagnostic sampling, not a
population estimate. On a snapshot mismatch the command returns nonzero and emits **no controls**;
it still checks the two public sample IDs and traces for whatever evidence survives.

The command scans the log once, reads headers in the run directory and reads payloads only for
matched traces. [`RunFiles.Start`](../../src/Factory.Core/Stages/RunFiles.cs) keeps normally the
newest 100 invocation files, not 100 complete traces. Match on `factory_run` header trace, role and
issue, never file names or attempt numbers. `prompt_utf8_bytes` measures text in the first captured
Pi user message (like `CapturedRun.Read`), not the system/tool definitions or a provider's request
size. `first_observed_input` sums reported input, cache reads and cache writes from the first
observed assistant end; peak/last and `reported_*` usage sums stay within that invocation. Compare
these sums with the event totals to check how much of the recorded usage the files explain.
`input_reports` counts the observed assistant ends with any input usage. Only a sole retained header
consistent with an event recording one attempt and no fallback is labeled `initial_invocation`;
otherwise the earliest retained stream may already be a retry/fallback. A partial stream's first
observed end need not be the first call. Compare these separately from cumulative event tokens.
`assistant_ends` counts reported completions (including error/aborted endings), a proxy, not a total
provider call count. No exact run-wide count is available. `repeat_name` counts starts after the
first of a given name per invocation; `repeat_name_args` uses equal names and JSON argument
objects (key order ignored). The name/argument coverage counts tell how many starts could actually
be compared; if starts exist but none had the needed fields, the respective repeat count is unknown.
Neither measure compares tool results or exports names, arguments or hashes. A terminal marker is
not a completeness guarantee. Missing data are JSON `null` or a fixed
unavailable classification; zero only means an observed or recorded zero in the named field.

```bash
python3 -I - ~/.local/state/factory/events.jsonl ~/.local/state/factory/runs '' <<'PY'
import json, math, re, sys
from collections import Counter, defaultdict
from datetime import datetime
from decimal import Decimal, ROUND_HALF_UP
from pathlib import Path

# #294's displayed rows, oldest first; taken from the supplied snapshot, not fetched.
# day/time event trace issue cost ratio input output load-in-k minutes timeout (1/0)
DISPLAY = '''23T20:38 01a2a4a0-1137-732f-826c-5158f54cdbb3 3037d35f17ea2cca158073ce0f2cfe0c 272 3.052 5.5 10484591 55770 1448 9.7 0
23T21:22 01a2a4c9-1c39-7158-b6e1-888317424c6c bc048e1c3a3dde5fc570cacd47bfd48c 370 4.487 8.1 15306306 53084 2067 11.3 0
23T21:28 01a2a4cd-d32e-720c-a19b-56029f1b1300 936150598bedc8a469a6051acf8a5557 369 4.543 8.2 16738802 71630 2177 15.1 1
23T22:31 01a2a507-b0da-7041-839e-86e264828cf8 540d9ed73f95dd9b2813eecaf51441d7 369 2.468 4.4 8324966 41165 1157 8.3 0
24T07:09 01a2a6e1-c310-7b98-9b89-dc2386472f7e b2c6f0ed503aea6deb34674337ff5c79 354 2.965 5.3 11616658 28126 1411 15.1 1
24T12:09 01a2a7f5-065d-7124-8fd1-05f1668eace8 166dd7ebe85bdb6a770b319ae11a8553 421 4.770 8.6 19106702 50030 2297 15.1 1
24T12:27 01a2a805-000f-74e0-83be-deae4817b90e c48520ceaed52c2b8fe186e3dd4c1210 429 2.700 4.9 9510877 35118 1262 7.3 0
24T13:23 01a2a838-9fb3-7e6c-9360-a53e4aaee48e 1f7ddccc692acb2e8c7d5f6d9d1d2a7e 422 1.959 3.5 6574485 21418 895 5.2 0
24T14:23 01a2a86f-9138-77d8-b41a-537b0f2384ea af08880eb7db5763f1d040273ccf0300 410 3.787 6.8 13892512 52118 1797 13.1 0
24T16:07 01a2a8cf-0ad5-7db3-b8d5-6ded288c2780 f5ebf401a8d3980f7eef4b92f563ecfe 430 1.868 3.4 5603473 16006 818 3.5 0
24T16:36 01a2a8e9-652f-7b1b-9435-0d0837de03e8 ff7f870e4e0317f0be3a78a4c488fdc8 458 2.749 4.9 10214770 29794 1294 7.8 0
24T16:42 01a2a8ef-3803-7532-8695-98b1d9106fe7 b9659566ee93b4bdfb7ae242d9d3499a 466 2.192 3.9 7165838 41289 1028 8.9 0'''
DISPLAY = [line.split() for line in DISPLAY.splitlines()]
SAMPLES = [DISPLAY[0], DISPLAY[5]]
FACTORY = 'DanielDziubecki/ai-factory'
TICK = 10_000_000
DAY = 86400 * TICK
TS = re.compile(r'(\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d)(?:\.(\d{1,7}))?(Z|[+-]\d\d:\d\d)', re.ASCII)


def ticks(value):
    m = TS.fullmatch(value) if isinstance(value, str) else None
    if not m:
        return None
    try:
        d = datetime.fromisoformat(m[1])
    except ValueError:
        return None
    offset = 0
    if m[3] != 'Z':
        h, minute = int(m[3][1:3]), int(m[3][4:])
        offset = 60 * h + minute
        if offset > 840 or minute > 59:
            return None
        offset *= 1 if m[3][0] == '+' else -1
    n = (d.toordinal() - 1) * DAY + (d.hour * 3600 + d.minute * 60 + d.second - 60 * offset) * TICK
    n += int((m[2] or '').ljust(7, '0'))
    return n if 0 <= n < 3652059 * DAY else None


def utc(n):
    day, rest = divmod(n, DAY)
    sec, frac = divmod(rest, TICK)
    return f'{datetime.fromordinal(day + 1):%Y-%m-%d}T{sec // 3600:02}:{sec // 60 % 60:02}:{sec % 60:02}.{frac:07}Z'


def obj(line):
    try:
        x = json.loads(line)
        return x if isinstance(x, dict) else None
    except (ValueError, RecursionError):
        return None


def number(x):
    return type(x) in (int, float) and math.isfinite(x) and x >= 0


def integer(x):
    return x if type(x) is int and 0 <= x < 2**63 else None


def identifier(x, pattern):
    return x if isinstance(x, str) and re.fullmatch(pattern, x) else None


def event_id(e):
    return identifier(e.get('id'), r'[0-9a-f]{8}-(?:[0-9a-f]{4}-){3}[0-9a-f]{12}')


def trace_id(e):
    return identifier(e.get('trace_id'), r'[0-9a-f]{32}')


def eligible(e):
    stage, outcome, cost = e.get('stage'), e.get('outcome'), e.get('cost_usd')
    return (stage != 'judge' and (stage, outcome) != ('tick', 'waits') and e.get('actor') == stage
            and type(e.get('model')) in (str, bool, int, float) and outcome != 'budget_exceeded'
            and number(cost) and cost > 0)


def shown(x, places):
    return format(Decimal(f'{x:.15g}').quantize(Decimal(1).scaleb(-places), rounding=ROUND_HALF_UP), 'f')


def timed_out(e):
    error = e.get('error')
    if e.get('outcome') == 'done' or e.get('outcome') == 'escalate':
        return False
    return error.startswith('timed out after ') if isinstance(error, str) and error else None


def matches(e, row, median=None):
    minute, ident, trace, issue, cost, ratio, ti, to, load, mins, timeout = row
    repo = FACTORY if issue == '272' else 'DanielDziubecki/job-radar'
    when = ticks(e.get('ts'))
    values = (e.get('cost_usd'), e.get('load'), e.get('duration_ms'))
    return (when is not None and utc(when)[:16] == '2026-12-' + minute
            and (e.get('id'), e.get('trace_id'), e.get('repo'), e.get('issue')) == (ident, trace, repo, int(issue))
            and eligible(e) and e.get('stage') == 'reviewer'
            and e.get('outcome') == ('needs_human' if timeout == '1' else 'done')
            and timed_out(e) is (timeout == '1') and all(map(number, values))
            and (shown(values[0], 3), shown(values[1] / 1000, 0), shown(values[2] / 60000, 1)) == (cost, load, mins)
            and (integer(e.get('tokens_in')), integer(e.get('tokens_out'))) == (int(ti), int(to))
            and (median is None or shown(values[0] / median, 1) == ratio))


class Unverified(Exception):
    pass


def require(ok, reason):
    if not ok:
        raise Unverified(reason)


def verify(events, close):
    minute = ticks('2026-12-26T05:17:00Z')
    judges = [(t, e) for t, e in events if t is not None and minute <= t < minute + 60 * TICK
              and (e.get('repo'), e.get('issue'), e.get('stage'), e.get('reason')) ==
              (FACTORY, 294, 'judge', 'cost-outlier:reviewer count 7')
              and e.get('outcome') in ('friction_opened', 'friction_updated')]
    require(len(judges) == 1, 'missing_or_ambiguous_snapshot_judge')
    now, judge = judges[0]
    start = now - 7 * DAY
    runs = [(t, e) for t, e in events if t is not None and start < t <= now and eligible(e)]
    if any(number(e.get('load')) for _, e in runs):
        runs = [(t, e) for t, e in runs if number(e.get('load'))]
    reviewer = [(t, e) for t, e in runs if e.get('stage') == 'reviewer']
    require(len(reviewer) >= 6 and len(reviewer) == 225, 'reviewer_cohort_size_mismatch')
    ids = [event_id(e) for _, e in reviewer]
    require(None not in ids and len(set(ids)) == len(ids), 'missing_or_duplicate_cohort_event_id')
    costs = sorted(float(e['cost_usd']) for _, e in reviewer)
    mid = len(costs) // 2
    median = costs[mid] if len(costs) % 2 else (costs[mid-1] + costs[mid]) / 2
    require(shown(median, 3) == '0.556', 'published_median_mismatch')
    limit = 3.0 * median
    outliers = sorted(((t, e) for t, e in reviewer if e['cost_usd'] > limit), key=lambda r: r[0])
    require(len(outliers) == 22, 'outlier_count_mismatch')
    require(all(matches(e, row, median) for (_, e), row in zip(outliers[-12:], DISPLAY)), 'displayed_evidence_mismatch')
    recurrence = None
    if close:
        closed = ticks(close)
        require(closed is not None and closed < now, 'invalid_predecessor_close_time')
        recurrence = sum(t > closed for t, _ in outliers)
        require(recurrence == 7, 'recurrence_count_mismatch')
    baseline = dict(status='verified_against_snapshot', judge_event_id=event_id(judge),
                    start_exclusive_utc=utc(start), end_inclusive_utc=utc(now), runs=len(reviewer),
                    median_usd=median, cutoff_usd=limit, outliers=len(outliers), displayed=12,
                    recurrence_reported=7, recurrence_checked=recurrence)
    return baseline, [e for _, e in outliers[-12:]], [(t, e) for t, e in reviewer if e['cost_usd'] <= limit]


def agreement(a, b, field):
    x, y = a.get(field), b.get(field)
    if not all(isinstance(s, str) and s for s in (x, y)):
        return 'unknown'
    return 'same' if x == y else 'different'


def control_for(sample, controls, median):
    def key(candidate):
        t, e = candidate
        repo = agreement(sample, e, 'repo') == 'same'
        model = agreement(sample, e, 'model') == 'same'
        return (not repo, not model, abs(e['cost_usd'] - median), t, event_id(e))
    return min(controls, key=key)[1]


def text_bytes(content):
    if isinstance(content, list):
        texts = [p['text'] for p in content if isinstance(p, dict) and p.get('type') == 'text'
                 and isinstance(p.get('text'), str)]
        content = ''.join(texts) if texts else None
    return len(content.encode('utf-8', errors='replace')) if isinstance(content, str) else None


def stream(lines, header):
    inputs, outputs, costs = [], [], []
    names, identical = set(), set()
    starts = names_seen = args_seen = repeat_name = repeat_args = valid = 0
    damaged = ended = seen_user = False
    size = None
    for line in lines:
        row = obj(line)
        if row is None:
            damaged = True
            continue
        valid += 1
        kind, msg = row.get('type'), row.get('message')
        ended = ended or kind == 'agent_end'
        if kind == 'tool_execution_start':
            starts += 1
            name, args = row.get('toolName'), row.get('args')
            if isinstance(name, str) and name:
                names_seen += 1
                repeat_name += name in names
                names.add(name)
                if isinstance(args, dict):
                    args_seen += 1
                    signature = (name, json.dumps(args, sort_keys=True, separators=(',', ':')))
                    repeat_args += signature in identical
                    identical.add(signature)
        if isinstance(msg, dict) and msg.get('role') == 'user' and kind == 'message_start' and not seen_user:
            seen_user = True
            size = text_bytes(msg.get('content'))
        if isinstance(msg, dict) and msg.get('role') == 'assistant' and kind == 'message_end':
            u = msg.get('usage')
            u = u if isinstance(u, dict) else {}
            parts = [v for k in ('input', 'cacheRead', 'cacheWrite') if (v := integer(u.get(k))) is not None]
            inputs.append(sum(parts) if parts else None)
            if (n := integer(u.get('output'))) is not None:
                outputs.append(n)
            cost = u.get('cost')
            if isinstance(cost, dict) and number(cost.get('total')):
                costs.append(cost['total'])
    known = [v for v in inputs if v is not None]
    return dict(attempt=integer(header.get('attempt')), prompt_utf8_bytes=size,
                tail='terminal_marker_seen' if ended and not damaged else 'partial',
                assistant_ends=len(inputs) if valid else None, tool_starts=starts if valid else None,
                tool_names_observed=names_seen if valid else None, tool_args_observed=args_seen if valid else None,
                repeat_name=repeat_name if valid and (names_seen or not starts) else None,
                repeat_name_args=repeat_args if valid and (args_seen or not starts) else None,
                input_reports=len(known) if valid else None, first_observed_input=inputs[0] if inputs else None,
                peak_observed_input=max(known) if known else None, last_observed_input=inputs[-1] if inputs else None,
                reported_input_tokens=sum(known) if known else None, reported_output_tokens=sum(outputs) if outputs else None,
                reported_cost_usd=sum(costs) if costs else None)


def headers(directory, targets):
    found = defaultdict(list)
    skipped = 0
    try:
        paths = sorted(p for p in directory.iterdir() if p.suffix == '.jsonl' and not p.is_symlink() and p.is_file())
    except OSError:
        return found, 'missing_directory' if not directory.exists() else 'unreadable_directory', None
    for path in paths:
        try:
            with path.open(encoding='utf-8', errors='replace') as f:
                h = obj(f.readline())
                if h is None or h.get('type') != 'factory_run' or ticks(h.get('ts')) is None:
                    skipped += 1
                    continue
                trace = trace_id(h)
                if trace in targets and h.get('role') == 'reviewer' and h.get('issue') in targets[trace]:
                    found[trace, h['issue']].append((ticks(h['ts']), h, stream(f, h)))
        except (OSError, ValueError, RecursionError):
            skipped += 1  # vanished, unreadable or damaged; don't print path or content
    return found, 'scanned', skipped


def summarize(e, fallback_row, by_trace, streams, directory_status):
    source = e or {}
    ident, trace, issue = (event_id(e), trace_id(e), e.get('issue')) if e is not None else (
        fallback_row[1], fallback_row[2], int(fallback_row[3]))
    attempt = integer(source.get('attempt'))
    fallback = source.get('fallback_from')
    same_trace = by_trace.get(trace)
    invocations = sorted(streams.get((trace, issue), []), key=lambda r: r[0])
    ordered = len(invocations) == 1 or (len(invocations) > 1 and invocations[0][0] < invocations[1][0])
    first = invocations[0][2] if ordered else {}
    initial = (len(invocations) == 1 and attempt == first.get('attempt') == 1 and fallback is None
               and source.get('model') == invocations[0][1].get('model'))
    outcome = source.get('outcome')
    metrics = {k: integer(source.get(k)) for k in ('duration_ms', 'tokens_in', 'tokens_out')}
    metrics.update({k: source[k] if number(source.get(k)) else None for k in ('cost_usd', 'load')})
    return dict(event_id=ident, trace_id=trace, issue=integer(issue), **metrics,
                event_status='matched' if e is not None else 'sample_event_missing_or_mismatched',
                outcome=outcome if outcome in ('done', 'needs_human', 'escalate') else None,
                timed_out=timed_out(source), attempt=attempt,
                rejected_output='recorded' if source.get('rejected') else ('not_recorded' if e else 'unknown'),
                output_retry='recorded' if attempt is not None and attempt > 1 else ('not_recorded' if attempt == 1 else 'unknown'),
                provider_fallback='recorded' if fallback else ('not_recorded' if e else 'unknown'),
                diagnose_row=('unknown' if e is None or same_trace is None else
                              'same_event' if same_trace is e else 'different_event'),
                stream=dict(status=directory_status if directory_status != 'scanned' else
                            ('matched_headers' if invocations else 'no_matching_header' if trace else 'no_trace_id'),
                            first_scope='initial_invocation' if initial else 'earliest_retained' if ordered else 'unknown',
                            prompt_utf8_bytes=first.get('prompt_utf8_bytes'), total_model_calls=None,
                            invocations=[r[2] for r in invocations]))


def main(log, directory, close):
    events, by_id, by_trace = [], defaultdict(list), {}
    try:
        with log.open(encoding='utf-8', errors='replace') as f:
            for line in f:
                e = obj(line)
                if e is not None:
                    events.append((ticks(e.get('ts')), e))
                    if event_id(e):
                        by_id[event_id(e)].append(e)
                    if trace_id(e):
                        by_trace[trace_id(e)] = e  # EventReader.ByTrace: last matching row, not necessarily costed
        baseline, visible, controls = verify(events, close)
        pairs = [(visible[i], control_for(visible[i], controls, baseline['median_usd'])) for i in (0, 5)]
        selected = [(e, None) for pair in pairs for e in pair]
    except (Unverified, OSError) as exc:
        reason = str(exc) if isinstance(exc, Unverified) else 'event_log_missing_or_unreadable'
        baseline, pairs, selected = dict(status='unverified', reason=reason), [], []
        for row in SAMPLES:
            records = by_id[row[1]]
            e = records[0] if len(records) == 1 and matches(records[0], row) else None
            selected.append((e, row))

    targets = defaultdict(set)
    for e, row in selected:
        if e is None:
            targets[row[2]].add(int(row[3]))
        elif trace_id(e) is not None and integer(e.get('issue')) is not None:
            targets[trace_id(e)].add(e['issue'])
    streams, status, skipped = headers(directory, targets)
    measurements = [summarize(e, row, by_trace, streams, status) for e, row in selected]
    result = dict(cohort=baseline, unreadable_or_invalid_run_files=skipped)
    if pairs:
        result['pairs'] = [dict(outlier=measurements[2*i], control=measurements[2*i+1],
                                repo_match=agreement(a, b, 'repo'), model_match=agreement(a, b, 'model'),
                                outcome_match=agreement(a, b, 'outcome')) for i, (a, b) in enumerate(pairs)]
    else:
        result['snapshot_samples'] = measurements
    print(json.dumps(result, indent=2, allow_nan=False))
    return 0 if pairs else 1


try:
    sys.exit(main(Path(sys.argv[1]), Path(sys.argv[2]), sys.argv[3]))
except (ValueError, OverflowError, RecursionError, OSError):
    sys.exit('{"cohort":{"status":"unverified","reason":"unreadable_or_unsupported_local_data"}}')
PY
```

Compare invocation rows separately: a larger repair prompt is not a larger *starting* prompt.
`rejected_output: recorded` can mean a rejection on the final allowed attempt, without another
invocation; `output_retry: recorded` means an attempt number above one. `not_recorded` only refers
to the event, not to provider-internal retries. If event totals and retained usage disagree, don't
fill in a gap with zero: missing or partial streams are not evidence of no activity. A missing
trace, missing/expired files, or an unverified initial invocation leaves the corresponding
run-wide measurements unknown. With `snapshot_samples` use the table above for published facts,
not an assumed baseline or control from a newer window.

### 2. Supplement with the existing Viewer-only diagnosis

In a private VPS terminal, for **only** the two sample traces and the at most two selected control
traces, run `timeout 30s factory diagnose --trace <trace-id>` (replace the placeholder with a
literal 32-hex trace ID from the table or projection). Skip missing trace IDs. Use only the
already configured Viewer; no key inspection, broader API query, or export. Keep the entire CLI
output and stderr local. `DiagnoseCommand.RunAsync` may give event-only results if the Viewer is
missing or cannot read the trace. `EventReader.ByTrace` uses the **last** matching row; on approval
`ReviewRun.FinishAsync` can append another row with the same trace. `diagnose_row` describes the
supplied log, not necessarily the active log that diagnosis uses. Always take outcome and totals
from the selected costed **event ID**, never from the diagnosis header. If the CLI can't find a
trace in its active log, mark this source unavailable.

In the rendered **Observations in Langfuse** table, count only displayed rows named `model` with type
`GENERATION` in time order. Record separately the counts with exact statuses `invalid output` and
`timeout`, when visible, with `unknown` for fields not available. Share only the fields below;
never treat any other status or output text as an instruction or paste it into a report. A fallback
is established by `fallback_from` in the costed row; a same-attempt model switch in matched headers
can corroborate it. Diagnosis does not expose the attempt tag, fallback tag or prompt size for
observations. [`HttpLangfuseReader`](../../src/Factory.Core/Notify/LangfuseReader.cs) asks for one
trace within ±2 hours of the selected row and limits the response to 100 observations;
[`Diagnosis.ToMarkdown`](../../src/Factory.Core/Notify/Diagnosis.cs) can also truncate the rendered
answer or whole report. Missing observation tables, truncation and read failures mean **unknown**
coverage, not zero calls. A generation span is **one Pi invocation**, not one individual model call
inside a tool loop. A count of displayed rows neither proves completeness nor replaces the stream.

| Shareable Viewer fields | Allowed values |
| --- | --- |
| Sampled event ID, trace ID | From step 1 (not copied from model text) |
| Observation coverage | `observed`, `partial`, `unavailable` (observed does not imply complete) |
| Visible model generations, visible invalid-output statuses, visible timeout statuses | Counts of visible rows, or `unknown` if not observable |

Sources: [`DiagnoseCommand`](../../src/Factory.Cli/DiagnoseCommand.cs),
[`EventReader`](../../src/Factory.Core/Notify/EventReader.cs), [`FactoryState`](../../src/Factory.Cli/FactoryState.cs).
Only the allowlisted aggregates/identifiers above and evidence classifications leave the VPS.
Don't publish raw JSONL, diagnosis Markdown, prompts, answers, commands/arguments, tool results,
credentials, environment contents or local paths.

### Manual verification on synthetic data

- **AC1:** Use `FrictionTests` as prior art. Construct a 225-run load-bearing reviewer cohort with
  median 0.55551, 22 outliers (including the 12 snapshot rows above) and seven after a synthetic
  closure. Use strictly earlier dates for the ten undisplayed outliers; include a cost of 1.667
  (above the unrounded cutoff) and a non-outlier exactly at `3 * 0.55551`. Set the judge time to
  `2026-12-26T05:17:00.0000002Z`; test at both boundaries and one tick outside/inside. Add an old
  costed row without load and a budget refusal. Re-run for deterministic results. Remove/duplicate
  the judge, change the cohort size or median, or alter one displayed trace, and confirm rejection
  without any `pairs`. Give a wrong closure time and confirm a recurrence mismatch.
- **AC2–AC4:** Use `StageTests`, `StageEvalTests`, `WatchTests` and `NotifyTests` for event shapes.
  Add equal-distance matched controls and a closer mismatched control. Put an approval with the
  completed sample's trace after its costed row. Supply two same-attempt headers with different
  models, a later output retry, repeated tool starts with equal arguments, and a timed-out file
  with one assistant end and a malformed tail. Include a decoy with a different trace. Check the
  observed counts, first/peak usage, missing control files, original costed outcome, and match
  labels. In a local synthetic diagnosis table, include multiple `model` generations, an invalid
  output, a timeout and ordinary spans; tally only the allowed observation fields. Try an absent
  or cut-off table and mark affected counts unknown. Use distinct private marker text in prompts,
  answers, status, arguments and results; check that none appears in the shareable projection.
