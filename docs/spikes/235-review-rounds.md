# Spike #235: why the factory's own developer and reviewer take 3 rounds per issue

The judge filed `metric:loop_rounds:reviewer:DanielDziubecki/ai-factory` (#235). Over the 7 days up to
2026-12-22 05:17 UTC, the reviewer gave a median of 3 verdicts per issue (p90 4) on the 14 factory-self
issues it judged. friction.yml `detectors.metrics.loop_rounds_at_least` is 3. The finding's Count is 27.
Four of the five issues in #235's evidence (#146, #149, #184, #185) ended in `rounds_out` at
budgets.yml `loops.review_rounds` (3). The fifth, #168, escalated because the built panel's colours
couldn't be checked. This document explains how the number is computed and what counts as a round.
It sorts the blocker and major findings of those five issues into three classes, and gives Daniel
read-only commands that print every value the developer couldn't read.

The document is read from the code on `main` and from the git history in the factory's checkout. The
developer who wrote it couldn't read the review comments on GitHub (the sandbox has no GitHub login, and
the developer stage doesn't contact GitHub), the VPS's `events.jsonl` or Langfuse. So every finding, and
so every class, is written **not available to the developer**, next to the read-only command that
prints it. No finding, count or class here is estimated.

**This spike changed no prompt, budget, threshold or friction.yml.** The only file it adds is this one.
`factory/**` (budgets.yml `review_rounds`, friction.yml `loop_rounds_at_least`, the prompts, the
schemas), `src/**`, `tests/**`, `scripts/**`, `.github/**` and `products/**` are untouched. The fixes
at the end are proposals for Daniel.

## How #235's number is computed

**The window.** `factory judge` (`src/Factory.Cli/JudgeCommand.cs`) takes `now` once and calls
`Detectors.Find` (`src/Factory.Core/Friction/Detectors.cs`). `Find` drops the tick's journaled waits
and every `judge` event, sets `from = now − friction.yml window_days` (7), and passes the rest to
`Detectors.MetricLimits`. That method groups events by `repo` (issue above 0) and calls
`Metrics.Window(events, [], from, now)` (`src/Factory.Core/Ui/Metrics.cs`), whose window is
**[from, now)**. `Window` ends with `Loops = Metrics.Loops(byIssue, In, to)`, and `MetricLimits` hands
those loops to `Detectors.LoopLimits`.

**A round.** `Metrics.Pairs` lists the author–critic pairs, among them `("developer", "reviewer")`.
For each pair, `Metrics.Loops` takes every event of an issue for which `Metrics.Decision(e, "reviewer")`
holds and whose `ts` is before the window's end (`Spend.Ts(e) < to`). `Decision` holds when `stage` is
`reviewer`, `model` is absent, and `outcome` is `approve`, `changes`, `escalate` or `rounds_out`. Those
events are counted over the issue's **whole history up to the window's end**, not only inside the
window. An issue is *judged* when at least one of its verdicts is in the window. Its rounds are the
number of those verdicts.

**Median and p90.** `Metrics.Median` and `Metrics.P90` call `Metrics.Quantile(xs, 0.5 / 0.9)`, which
uses the **nearest rank**: it sorts the list and takes element `ceil(q·n)` (counting from 1, clamped
to 1…n). With 14 issues, the median is the 7th smallest count and the p90 is the 13th. So "median 3"
means at least 7 of the 14 issues had three or more reviewer verdicts.

**The finding.** `Detectors.LoopLimits` files `metric:loop_rounds:<critic>:<repo>` when
`l.MedianRounds is { } rounds && rounds >= limits.LoopRoundsAtLeast` and
`Verdicts("changes", "escalate", rounds_out)` is not empty. **The check is `>=`, so a median of exactly
3 meets the limit of 3.** The friction text's "wants fewer than 3" says the same. `Verdicts` is every
reviewer event with no model and one of those outcomes, with `ts` in **[from, now)**, on any issue of
the product. It is both the evidence and the Count (27). So the Count is a number of non-approval
events in the window, not of issues. It leaves out approvals and the rounds before the window that the
median includes.

**How a third round ends.** budgets.yml `loops.review_rounds: 3` bounds the
`{from: in-review, to: in-dev, by: reviewer, on: changes, bound: review_rounds}` row of transitions.yml.
`IssueStage.Decide` (`src/Factory.Core/Stages/IssueStage.cs`, `DecideMove`) counts the round as
`EventReader.MovesSinceHuman(repo, issue, "in-review", "in-dev") + 1`. At the bound there are two
branches:
- **No blocker (ADR-053).** `IssueStage.HasBlocker(output)` is false and transitions.yml has
  `{from: in-review, to: ready-to-merge, by: system, on: rounds_out}`. The outcome is
  `IssueStage.RoundsOutOutcome` (`rounds_out`), with actor `system`. For a product that isn't an MVP
  (factory-self has no MVP stage), the PR is held with `attention:needs-human`. The summary is
  `IssueStage`'s own fixed text: "The reviewer's last round (budgets.yml loops.review_rounds) found no
  blocker, so the factory stopped asking for changes. Merge the PR if you …". That is the text
  #235 quotes for #146, #149, #184 and #185. What the round still found goes to a follow-up issue
  (`IssueStage.FollowUpBody`).
- **A blocker remains.** The outcome is `escalate` to needs-human, and the summary is
  `HumanBrief.RoundsOut(...)` (`src/Factory.Core/Stages/HumanBrief.cs`): "The reviewer still asks for
  changes after round N of M (budgets.yml loops.review_rounds), so the factory stopped the loop. …".
  `HumanBrief.RoundsOut` writes only this escalate-on-blocker brief. It isn't the no-blocker
  `rounds_out` path.

`HasBlocker` checks only for `blocker`. A third round with `major` findings still ends as `rounds_out`,
so a `major` finding costs a round in rounds 1 and 2, and only a follow-up issue in round 3.

**What else counts as a round.** As spike #184 (`docs/spikes/184-job-radar-review-rounds.md`, on
branch `factory/184-friction-danieldziubecki-job-radar`, not on `main`) found for job-radar, a red CI run
is sent back by `StageCommand.SendBackForCiAsync` (`src/Factory.Cli/StageCommand.cs`) with
`PullRequestChecks.ChangesResult()` through `IssueStage.Decide`. It is logged as a `reviewer` `changes`
(or `rounds_out` at the bound) with no model run. Its comment is `PullRequestChecks.SendBack`: it starts
with "## Review: changes requested", names the head as "CI failed on <url> at `<sha>`", and ends with
"Written by the factory's `reviewer` stage, from CI; no model ran." So **a CI send-back is a round in the
metric, but it has no findings to classify**. The commands below tell the two apart by that footer.
Another case: after a no-blocker `rounds_out`, `ReviewRun.FinishAsync` (`src/Factory.Core/Stages/Review.cs`)
writes a second `approve` record only for an MVP (ADR-097). factory-self isn't an MVP, so it doesn't
double-count here.

## Where the findings are, and what they look like

`ReviewRun.FinishAsync` renders each model review with `OutputMarkdown.Review`
(`src/Factory.Core/Stages/OutputMarkdown.cs`), posts it on the PR (`PostedComment.PostAsync`), and, when
the verdict moves the issue (changes, escalate, rounds_out), posts it on the issue too
(`IssueStage.ApplyAsync`). It refuses to post when the PR's head moved during the run, so each posted
review is of the head it names. The format:
- the first line is `## Review: approved | changes requested | a human decides`;
- an optional `> **In short:** <brief>`;
- `Reviewed <PR url> at `<head sha>`.`, the reviewed head;
- `### Acceptance criteria`, then `### Spec` and `### Standards`, each a table
  `| Severity | Where | Finding | Suggestion |` sorted worst first. `Where` is `` `file:line` ``,
  `` `file` `` or empty;
- the footer starting `OutputMarkdown.FooterStart("reviewer")`:
  "<sub>Written by the factory's `reviewer` stage".

A finding's severity is `blocker`, `major`, `minor` or `nit` (factory/schemas/review.schema.json).
`$defs.blocking` is `blocker` or `major`: the severities that send a PR back, by the reviewer prompt's
rule that `approve` needs no blocker and no major finding. This document classifies those two
severities and only counts the minor and nit findings per round.

## The three classes

Each blocker or major finding gets exactly one class:
- **reviewer couldn't see**: the finding can't be checked from the diff and the review sandbox. The row
  must name what the reviewer lacked: a built page or its screenshots, a running service, the VPS's log.
  Without that, a finding is never put in this class (AC6).
- **came up later**: the problem already existed in a head that an earlier round reviewed, at the same
  file and line or the same code, but no earlier round raised it. This is checked with `git show
  <earlier head>:<file>` (command 3 below). If that check can't be run, the finding stays
  unclassified. It is never guessed.
- **developer missed**: the spec, AGENTS.md or an earlier review already asked for it, and the head
  doesn't do it.

**Order when more than one fits:** *reviewer couldn't see* (only when the row names what was missing)
comes before *came up later*, and *came up later* comes before *developer missed*. So a finding that
was visible in an earlier reviewed head is *came up later* even if the developer could have fixed it
earlier (AC6).

**Extra rounds per class.** An issue's extra rounds are its rounds minus one. A `changes` round, or an
`escalate` round, is charged to a class when all its blocker and major findings have that class. It is
charged to *mixed* when they have more than one class, to *CI* when it is a CI send-back, and to
*unclassified* when any of its findings is unclassified. A `rounds_out` or `approve` round ends the
loop and is charged to nothing.

## The five issues, round by round

**What #235 itself states** (the 12 newest of its 27 evidence events; the times are the events' minutes):

| Issue | Events #235 quotes | Times (UTC) |
| --- | --- | --- |
| #146 | rounds_out | 12-19 07:58 |
| #149 | changes, rounds_out | 12-19 07:47, 08:04 |
| #168 | changes, changes, escalate | 12-19 15:34, 15:44, 15:52 |
| #184 | changes, changes, rounds_out | 12-20 06:28, 06:43, 06:55 |
| #185 | changes, changes, rounds_out | 12-20 06:01, 06:25, 06:37 |

The other 15 of the 27 events aren't listed in #235. Each issue's full round count, and which of the
14 issues the other 9 are, are **not available to the developer**. Command 4 prints them.

**What git shows.** The factory's checkout keeps a reflog of each `factory/<issue>-…` branch: one
developer commit set per round, each made after `Reset to origin/main`. It also keeps a reflog of the
remote-tracking ref (`refs/remotes/origin/factory/…`), which records each head fetched after the
factory pushed it. These are the heads that existed. Which of them each review read is in the review's
`Reviewed … at` line, and that is **not available to the developer**. The times alone don't settle it:
for #146 the last head was fetched at 07:57:51 and the `rounds_out` is at 07:58, too soon for a
15-minute review of that head. Read with
`git reflog show --date=iso refs/remotes/origin/factory/<branch>`.

| Issue (PR) | Branch | Heads in push order (fetched, UTC) | What each head's new commits say (developer's commit subjects) |
| --- | --- | --- | --- |
| #146 (PR #152, merged) | `factory/146-follow-up-to-125-refresh-the-factory` | `c5ab08b` (06:44), `c1ba7e4` (07:15), `26f5ca4` (07:41), `0789b70` (07:57) | 1: log filter shrinks, notes wrap, page id/tab test reads attributes; 2: "attribute-aware id and tab checks over every id, with mutation cases"; 3: the same in one commit; 4: "read live id and data-tab attributes, cover every id on main, ignore template contents" |
| #149 (PR #155, merged) | `factory/149-friction-danieldziubecki-job-radar` | `1d7cd25` (07:36), `4200b29` (07:45), `9edbd76` (08:02) | 1–2: the spike; 3: "shallow history stops the list builder, only answered post-ADR-086 critic runs show a negative, nested-past-limit lines skipped; fixtures reproduce as written". A later follow-up, #157, added `2a48f8b` ("tie a move's run by product, issue and job_id") |
| #168 (PR #171, merged) | `factory/168-restyle-the-factory-panel-after-railway` | `6b73000` (15:33), `86b5092` (15:42), `4d1c5f4` (15:50), `16bcd43` (16:37) | 1: tokens, contrast, amber allow-list tests and the restyle; 2: "Harden the #168 look tests: tiled grid, generated status dots, neutral inbox brief, spaced var(), pane border and position"; 3: "status dots keep their flex host … wait states stay amber"; 4, after the 15:52 escalation: "Mark a slow metrics loop in red, not amber … (#168 AC4)" |
| #184 (PR not available to the developer) | `factory/184-friction-danieldziubecki-job-radar` | `e1bbf0a` (06:26), `a65e0d2` (06:42), `c343c44` (06:53) | 1–2: "with a read-only replay"; 3: "with an offline read-only replay" |
| #185 (PR not available to the developer) | `factory/185-friction-danieldziubecki-job-radar-specs` | `72cc03b` (06:00), `6bcae3f` (06:22), `fa19f30` (06:36) | 1–2: the spike; 3: "a git lookup error never reads as an absent path; parse only the critique's own findings section; keep replay stdout to one line" |

Commit subjects are what the developer says it changed. They are not the reviewer's findings, so no
class below rests on them.

**Rows per round (AC3).** The table repeats one row per round that #235 quotes, plus one row per head
pushed before the first quoted event that a review must have read. Every finding cell is **not
available to the developer**: command 2 prints the reviewed head, the verdict, and each blocker and
major finding with its axis, severity, file and text, plus the minor and nit counts. Command 3 then
checks *came up later*.

| Issue | Round | Reviewed head SHA | Verdict | Blocker/major findings (severity, file, paraphrase) | Class | Fixed next round? |
| --- | --- | --- | --- | --- | --- | --- |
| #146 | 1–3 (before 07:58) | not available to the developer (candidates `c5ab08b`, `c1ba7e4`, `26f5ca4`, `0789b70`) | not available to the developer | not available to the developer | unclassified | not available to the developer |
| #146 | last | not available to the developer | rounds_out (no blocker) | not available to the developer; what remained is in the follow-up issue | unclassified | n/a: loop ended |
| #149 | before 07:47 | not available to the developer (`1d7cd25`?) | not available to the developer | not available to the developer | unclassified | not available to the developer |
| #149 | 07:47 | not available to the developer | changes | not available to the developer | unclassified | not available to the developer |
| #149 | 08:04 | not available to the developer (`9edbd76`?) | rounds_out (no blocker) | not available to the developer; follow-up #157 | unclassified | n/a: loop ended |
| #168 | 15:34 | not available to the developer (`6b73000`?) | changes | not available to the developer | unclassified | not available to the developer |
| #168 | 15:44 | not available to the developer (`86b5092`?) | changes | not available to the developer | unclassified | not available to the developer |
| #168 | 15:52 | not available to the developer (`4d1c5f4`?) | escalate | not available to the developer. The event's brief (quoted in #235): source checks cover the reported gaps, but the built panel's colours are unverified | unclassified (see below) | not available to the developer |
| #168 | after Daniel's answer | not available to the developer (`16bcd43`?) | not available to the developer | not available to the developer | unclassified | n/a: merged |
| #184 | 06:28 | not available to the developer (`e1bbf0a`?) | changes | not available to the developer | unclassified | not available to the developer |
| #184 | 06:43 | not available to the developer (`a65e0d2`?) | changes | not available to the developer | unclassified | not available to the developer |
| #184 | 06:55 | not available to the developer (`c343c44`?) | rounds_out (no blocker) | not available to the developer | unclassified | n/a: loop ended |
| #185 | 06:01 | not available to the developer (`72cc03b`?) | changes | not available to the developer | unclassified | not available to the developer |
| #185 | 06:25 | not available to the developer (`6bcae3f`?) | changes | not available to the developer | unclassified | not available to the developer |
| #185 | 06:37 | not available to the developer (`fa19f30`?) | rounds_out (no blocker) | not available to the developer | unclassified | n/a: loop ended |

A SHA with `?` is the head git shows as the newest before that event. It is a candidate only: the
review's `Reviewed … at` line decides it, and a CI send-back names its head the same way.

**#168's colours.** The escalation brief says what the reviewer lacked: the **built panel** (rendered
colours). That meets AC6's test for *reviewer couldn't see*. But the brief belongs to the round, not to
a finding. Which finding (or criterion) it refers to, and its severity, are not available to the
developer. So it stays unclassified until command 2 shows the row. The design itself had screenshots
(`design/issue-168/screens/`), but the PR's build did not: the reviewer's input on `main`
(factory/prompts/reviewer.md) is the diff, the files and the design's own screens, and nothing renders
the PR's `src/Factory.Cli/ui/`.

## Summary (AC5)

| Class | Findings | Extra rounds charged |
| --- | --- | --- |
| developer missed | 0 classified | 0 classified |
| reviewer couldn't see | 0 classified | 0 classified |
| came up later | 0 classified | 0 classified |
| mixed | n/a | 0 classified |
| CI send-back (no findings) | n/a | not available to the developer |
| **unclassified** | **all** of the five issues' blocker and major findings: their number is not available to the developer | **all** of the five issues' extra rounds. From #235's quoted events alone: at least 2 each for #168, #184 and #185 (three quoted verdicts each), at least 1 for #149 (two), and at least 0 for #146 (one). The exact totals are not available to the developer; command 4 prints them. Git shows 4 developer heads for #146, 3 for #149, 4 for #168, 3 for #184 and 3 for #185, but a head is not a verdict |

**Patterns across two or more issues.** None can be named per class, because no finding could be read.
Two things git shows, which are context, not classes:
- Three of the five (#149, #184, #185) are read-only spikes with a replay script. In each, the last head's
  commit subject is about hardening the replay: shallow history, a git lookup error read as an absent
  path, JSON nested past the decoder's limit, stdout to one line. This *may* be "came up later" (the same
  script read in round 1) or "developer missed" (an earlier review asked). Command 3 decides.
- Two of the five (#146, #168) are panel changes in `src/Factory.Cli/ui/app.css`, whose rounds mostly
  grow `tests/Factory.Core.Tests/UiTests.cs`. #146's CSS diff stayed at 3–4 lines across four heads,
  while its page tests changed every round. #168's CSS diff was the same in its first three heads.

## The commands that fill it in

All of them are read-only. Run them as Daniel, on any machine with `gh` logged in to read
`DanielDziubecki/ai-factory`, and the factory's checkout for git. No issue or comment text reaches a
shell: `gh api` writes JSON to a pipe, and `python3 -I` reads it from stdin as data. The numbers, the
branch names and the SHAs are written in by hand from this document.

**1. The PR of each issue** (for #184 and #185; #146 → #152, #149 → #155 and #168 → #171 are on `main`'s
merge commits):

```bash
for b in factory/184-friction-danieldziubecki-job-radar factory/185-friction-danieldziubecki-job-radar-specs; do
  gh pr list --repo DanielDziubecki/ai-factory --state all --head "$b" --json number,url,state
done
```

**2. Every review round of a PR, with its blocker and major findings.** It reads the PR's comments with
`gh api` (GET, paginated) and parses the `OutputMarkdown.Review` format above. Run it once per PR
(152, 155, 171, and the two from command 1):

```bash
D=$(mktemp -d)
cat > "$D/reviews.py" <<'PY'
import json, re, sys

FOOTER = "<sub>Written by the factory's `reviewer` stage"   # OutputMarkdown.FooterStart("reviewer")
CI = ", from CI; no model ran.</sub>"                       # PullRequestChecks.SendBack's footer
HEAD = re.compile(r" at `([0-9a-f]{40})`", re.ASCII)        # "Reviewed <url> at `<sha>`" / "CI failed on <url> at `<sha>`"
SEVERITIES = ("blocker", "major", "minor", "nit")

def clean(text, n):   # one line, no control characters, cut
    text = "".join(" " if (ord(c) < 32 or ord(c) == 127) else c for c in text)
    return text if len(text) <= n else text[: n - 1] + "…"

def comments(raw):    # gh api --paginate concatenates one JSON array per page
    dec, i, out = json.JSONDecoder(), 0, []
    while i < len(raw):
        while i < len(raw) and raw[i].isspace():
            i += 1
        if i >= len(raw):
            break
        v, i = dec.raw_decode(raw, i)
        out.extend(v if isinstance(v, list) else [v])
    return [c for c in out if isinstance(c, dict) and isinstance(c.get("body"), str)]

reviews = 0
for c in sorted(comments(sys.stdin.read()), key=lambda c: str(c.get("created_at", ""))):
    lines = c["body"].replace("\r\n", "\n").split("\n")
    first = next((l for l in lines if l.strip()), "")
    if not first.startswith("## Review:") or FOOTER not in c["body"]:
        continue
    reviews += 1
    m = HEAD.search(c["body"])
    source = "CI" if CI in c["body"] else "model"
    print(f"round {reviews}: {clean(str(c.get('created_at', '?')), 25)} head {m.group(1) if m else 'missing'} "
          f"verdict '{clean(first[len('## Review:'):].strip(), 40)}' source {source}")
    axis, low = None, {"minor": 0, "nit": 0}
    for l in lines:
        if l.startswith("### "):
            axis = l[4:].strip() if l[4:].strip() in ("Spec", "Standards") else None
            continue
        if l.startswith("## "):
            axis = None
            continue
        if axis is None or not l.startswith("| ") or l.startswith("| Severity |") or l.startswith("| ---"):
            continue
        cells = [x.strip() for x in l.strip().strip("|").split("|")]
        if len(cells) < 4 or cells[0] not in SEVERITIES:
            print(f"  unparsed row in {axis}: {clean(l, 160)}")
            continue
        if cells[0] in low:
            low[cells[0]] += 1
            continue
        print(f"  {axis} {cells[0]} {clean(cells[1].strip('`') or 'missing', 100)}: {clean(cells[2], 200)}")
    print(f"  minor {low['minor']}, nit {low['nit']}")
print(f"reviews: {reviews}")
PY
gh api --paginate repos/DanielDziubecki/ai-factory/issues/152/comments | python3 -I "$D/reviews.py"
```

A PR's comments are read through the issues endpoint because `PostedComment.PostAsync` posts a PR
comment, not a PR review. `OutputMarkdown.Cell` turns a `|` in a finding into `/`, so splitting a row
on `|` is safe.

**3. "Came up later": did the problem exist in an earlier reviewed head?** For a finding at
`<file>:<line>` raised in round N, look at the same file in the head that round N−1 reviewed (from
command 2). In the factory's checkout, after `git fetch origin`. A force-pushed head may survive only
in the local reflog. If it is gone, ask GitHub for it by SHA:

```bash
python3 -I - <<'PY'
import re, subprocess, sys
SHA = "0000000000000000000000000000000000000000"   # the earlier reviewed head, typed in from command 2
PATH = "docs/spikes/185-job-radar-spec-first-pass.md"   # the finding's file, typed in from command 2
if not re.fullmatch(r"[0-9a-f]{40}", SHA, re.ASCII) or PATH.startswith("-") or ".." in PATH.split("/"):
    sys.exit("not a full sha or a plain repo path")
r = subprocess.run(["git", "show", f"{SHA}:{PATH}"], capture_output=True, text=True)
if r.returncode != 0:
    sys.exit("not in this checkout: try gh api repos/DanielDziubecki/ai-factory/contents/<path>?ref=<sha> (GET); "
             "if neither has it, the finding stays unclassified")
sys.stdout.write("".join(f"{i:5} {l}\n" for i, l in enumerate(r.stdout.splitlines(), 1)))
PY
```

The finding is *came up later* when the lines it names (or the code it describes, if they moved)
are already in that output. It is *developer missed* when the spec, AGENTS.md or round N−1's review asked
for it. Otherwise it is unclassified, unless the row names what the reviewer lacked.

**4. Every reviewer verdict of the five issues, and the 14 judged issues** (the median's input), on
the VPS, read-only, standard library only:

```bash
python3 -I - ~/.local/state/factory/events.jsonl <<'PY'
import json, sys
REPO, ISSUES = "DanielDziubecki/ai-factory", {146, 149, 168, 184, 185}   # written in from #235
VERDICTS = {"approve", "changes", "escalate", "rounds_out"}               # Metrics.Decision
FROM, TO = "2026-12-15T05:17", "2026-12-22T05:18"   # #235's window to the minute; the judge event has the exact now
rows, judged = [], {}
with open(sys.argv[1], "r", encoding="utf-8", errors="replace") as f:
    for line in f:
        try:
            e = json.loads(line)
        except (ValueError, RecursionError):
            continue
        if not isinstance(e, dict) or e.get("repo") != REPO or e.get("stage") != "reviewer" \
                or e.get("model") is not None or e.get("outcome") not in VERDICTS:
            continue
        ts, n = str(e.get("ts", "")), e.get("issue")
        if not isinstance(n, int) or ts >= TO:
            continue
        judged.setdefault(n, []).append(ts)
        if n in ISSUES:
            rows.append((n, ts, e.get("outcome"), e.get("actor"), e.get("job_id")))
for r in sorted(rows):
    print(*r)
counts = sorted(len(v) for v in judged.values() if any(t >= FROM for t in v))
print("judged issues", len(counts), "rounds", counts)
PY
```

The bounds are compared as text, which is right for the log's UTC `ts` values (the stages stamp
`ts` from `GetUtcNow()`). This prints the rounds by event time with their `job_id`. A `changes` whose job has no reviewer run
with a `model` is a CI send-back, as spike #184's source rule says. The minute bounds are as precise as
#235 prints them. An event within a minute of either edge must be checked against the judge event's
exact `ts`.

## What this can and cannot show

- It can show, per round, what the reviewer asked for and whether the next head fixed it, once
  commands 2 and 3 have run. Then each row gets one class, and the summary counts follow.
- It can't say why the model missed something. A class says where the fix belongs: the developer's
  prompt or the spec checklist for *developer missed*, the reviewer's input for *reviewer couldn't
  see*, the reviewer's prompt for *came up later*.
- `HasBlocker` only checks for `blocker`, so a third round always ends the loop unless it holds a
  `blocker`. Majors in rounds 1–2 are what cost rounds.

## Proposals for Daniel (none applied)

Each is a proposal only. It would change `factory/**`, which only Daniel changes (via `factory ops
--issue 235`, or by hand).

1. **For *reviewer couldn't see*, #168's 15:52 escalation (the built panel's colours).** Give the
   reviewer screenshots of the PR's build for a ticket with `design/issue-<N>/`.
   `factory/design/screenshot.mjs` already renders the design's mockups. Rendering the PR's
   `src/Factory.Cli/ui/` the same way, and listing the images among the reviewer's inputs
   (factory/prompts/reviewer.md, models.yml), would let a look-and-feel criterion be checked rather than
   left unverified.
2. **For *came up later*, if commands 2–3 show the spike issues' later findings were already in round
   1's head.** Add one line to factory/prompts/reviewer.md: in round 1, read every file of the diff in
   full and raise all blocker and major findings at once. In later rounds, raise a new one only if it is
   in code the last round changed, or if it is a blocker.
3. **For *developer missed*, if command 2 shows a later round repeating an earlier round's finding.**
   Add one line to factory/prompts/developer.md: before committing, list each blocker and major finding
   of the latest review with the commit or test that fixes it. Or add a spec-checklist item in
   factory/prompts/refiner.md, for read-only spikes, that names the replay script's failure cases
   (shallow history, unreadable lines, a missing SHA) as acceptance, so the developer meets them in
   round 1.

Which of these is worth making depends on the per-class counts that commands 2–4 print. This spike
doesn't choose among them.
