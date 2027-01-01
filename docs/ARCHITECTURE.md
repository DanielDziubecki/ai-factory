# Architecture

## 1. Components

| Component | Runs where | Responsibility |
| --- | --- | --- |
| GitHub (public repos, ADR-014; private evals repo) | GitHub | System of record: issues = tickets, labels = state, PRs = deliverables, Projects = board |
| Factory runner | VPS, self-hosted GitHub Actions runner (label `factory`) | Runs `factory tick --all` from cron every two minutes for every registered product (stages, ADR-023, ADR-034, ADR-060), `factory-tick.yml` by hand, and `factory-commands.yml` on comments |
| Stage executor (`factory stage`, Phase 2 step 1) | VPS, outside every sandbox, as the factory's user (ADR-017) | Loads role prompt, schema and config; runs the model work inside the product's sandbox (`incus exec … pi -p`); validates the output; writes the event log and the Langfuse trace; moves the label |
| Agent harness | VPS, inside the product's Incus sandbox (ADR-011) | Pi headless (`pi -p --mode json`) with the `claude-code` and `openai-codex` providers on Daniel's subscriptions (ADR-010); Locus for develop/review/iterate (O-5) |
| Network allowlist | VPS (tinyproxy + Incus ACL) | Sandboxes reach only allowlisted hosts (ADR-011) |
| Attention labeler (`factory attention`, to build) | GitHub-hosted runner, `pull_request_target`; no sandbox, no tools | Jev labels PRs, issues and production intake `attention:needs-human`/`fyi`, fails closed (ADR-012) |
| Merge gate (`factory merge-gate`) | VPS, the tick's last step, outside every sandbox | Approved factory PRs: deterministic brakes, then Jev; merges a clear `no_attention`, otherwise waits for Daniel (ADR-013, ADR-035) |
| Deploy step (`factory deploy`) | VPS, beside the tick's stages, outside every sandbox; the smoke tests in the product's sandbox | After a merge: Railway staging, smoke tests, production, health; a failure opens a bug and rolls production back (ADR-062) |
| Risk classifier | VPS, called from CI and the merge stage | Deterministic tier from the diff (`factory risk`, src/Factory.Core/Risk) |
| Judge (`factory judge`) and factory-ops (`factory ops`) | VPS, outside every sandbox; the role in a borrowed sandbox with read-only tools | Daily, code finds recurring friction of the registered products in events.jsonl and files one `friction` issue per finding, outside the pipeline ([ADR-165](decisions/ADR-165-friction-stays-out-of-the-pipeline.md)), in this repo (found by its marker, not the label); factory-ops proposes a fix as a draft `[risk:high]` PR, never a brake, answer keys before ready; only Daniel merges (ADR-057) |
| Notifier (`INotifier`, ADR-021) | ntfy.sh, random topic | Push `needs-human`, escalations and budget stops to the phone with a short diagnosis and a link; a daily summary that starts with the panel's brief on what needs Daniel (ADR-080) |
| Observability stack | VPS, Docker Compose | OpenTelemetry Collector → Grafana (Tempo traces, Prometheus/Mimir metrics, Loki logs); Langfuse Cloud for LLM calls, through a collector that holds its keys (ADR-015) |
| Error tracking | VPS (GlitchTip) or Sentry SaaS | Production errors with fingerprints → production intake |
| herdr | VPS | Human view into live agent terminals when something is stuck |

## 2. Ticket state machine

State lives in exactly one `status:*` label per issue. Transitions are defined in
`factory/config/transitions.yml`; any transition not listed there is rejected. The one
exception is a plan issue (§3.1): it isn't a ticket, so an approved plan is closed without a
status label.

```
                  ┌──────────────────────────── needs-human ◄──────────────────────┐
                  ▼                                                                │
proposed ─► planned ─► refining ─► critique ─► ready ─► in-dev ─► in-review ─► ready-to-merge ─► merged ─► deployed
   │                      ▲           │                    ▲          │                │
   │                      └───────────┘ (changes, ≤3)      └──────────┘ (changes, ≤3)  └─► (high risk) needs-human
   └─► rejected
```

* `proposed`: suggested by an agent or production intake, waiting for triage.
* `idea` / `plan-review`: a new idea Daniel opened from the panel, and its plan under the plan
  critic's review, bounded by `plan_rounds`; the approved plan waits in `needs-human` (§3.1a).
* `planned`: accepted into the backlog, not started.
* `refining` / `critique`: spec loop, bounded by `budgets.yml: loops.spec_rounds` (§3.3).
* `ready`: spec approved, dependencies met.
* `design` (ADR-063): a ticket labelled `area:ui` goes `ready → design` first; the UX designer's
  mockup waits in `needs-human` for Daniel's `/approve` (back to `ready`, then `in-dev`) or `/answer`
  (back to `design`). See §3.4a.
* `in-dev` / `in-review`: implementation loop, bounded by `review_rounds`.
* `ready-to-merge`: all required checks green, review approved.
* `merged` / `deployed`: the deploy step (ADR-062) moves `merged` to `deployed` once main's head is live and healthy in production; a failed rollback moves it to `needs-human`.
* `needs-human`: an escalation is open; the issue holds one question with a default. A human
  exit must return to where the escalation came from (its origin, from the executor's records):
  the origin itself or a status it moves to directly; `rejected` is always allowed, and is the
  only exit when the origin is unknown.

`factory transition --from --to --by --on [--origin]` checks one move (exit 0 allowed, 1
rejected, 2 config error). Loading fails closed: every status must be a `status:*` label in
`labels.yml` and every actor a role in `models.yml`, `human` or `system`.

Other label families: `risk:low|medium|high`, `source:plan|agent|production|human`,
`type:feature|bug|chore|spike`, `area:ui` (ADR-063).

## 3. Stage details

### 3.1 Planning (product plan → tickets)
Input: `docs/PRODUCT_PLAN.md` in the product repo.
1. Planner (model A) produces milestones, epics and tickets with dependencies
   (`schemas/plan.schema.json`).
2. Plan critic (model B) reviews coverage, sizing, ordering and scope creep
   (`schemas/critique.schema.json`).
3. Up to 2 rounds (the critic runs on ideas only so far, §3.1a), then the plan is posted as one issue
   `Plan for <product>: <milestone keys>` with `status:needs-human` and `source:agent`
   (`factory stage planner --post`). The executor records the validated plan on the VPS
   (`~/.local/state/factory/plans/`, src/Factory.Core/Plans). `/approve` builds the plan from
   this record, never from the issue's text, which anyone who can edit the issue could change.
   A plan that `/approve` couldn't build (bad keys or types, dependencies that aren't ticket
   keys) is posted as a plain `status:proposed` proposal instead. **Human approves once per
   milestone** with `/approve`, or ends the plan with `/reject <reason>`.
4. `/approve` creates each milestone (`M1: <title>`, its goal as the description), then each
   ticket in the plan's order as an issue with `status:planned`, `source:plan`, its `type:*`
   label and the milestone. The body holds the summary, the acceptance hint, the dependencies
   as issue links, and the ticket's key. Every created object is recorded at once, so an
   approval that stops halfway says so, and the next `/approve` continues without creating a
   ticket twice. Then the plan issue is closed and loses its status label, and the reply lists
   the tickets by number and key. A plan whose planner reported an injection attempt
   (`injection_suspected`, also labelled `flag:injection-suspected`) can't be approved. The tick
   puts the tickets on the board (ADR-033).

### 3.1a A new idea (ADR-061)
Input: an issue Daniel opened with the panel's "New idea" form (`factory ui`): his title and
description, in the product's main repo, by the factory's account, with `status:idea` and
`source:human`.
1. The tick runs the idea planner (`idea_planner`, model A, read-only tools on main) on it: one
   milestone of tickets (`schemas/plan.schema.json`), posted as a comment; the issue moves to
   `plan-review`, and the executor records the plan under the idea's issue (the earlier round's
   record is deleted first). A question for Daniel moves it to `needs-human` instead.
2. The tick runs the plan critic (`plan_critic`, model B, read-only tools) on `plan-review`:
   `approve` moves it to `needs-human` for Daniel; `changes` sends it back to `idea` for the
   planner's next round, at most `loops.plan_rounds` (2), after which Daniel is asked.
3. Daniel decides once, on GitHub or in the panel's chat: `/approve` builds the recorded plan as
   for a product plan (step 4 of §3.1) and closes the idea, after checking that each `waits_for` number is an issue of the repo (ADR-175); `/answer <what to change>` sends it back
   to the planner; `/reject` ends it. The scheduler moves the new tickets.

### 3.1b A drafted idea (ADR-064)
"New idea" in `factory ui` opens a conversation with the `idea_chat` agent (read-only tools on the
product's main, the open and recent issues assembled by the executor and gated by Jev). It keeps a
current draft (`schemas/idea-draft.schema.json`): title, type, size, problem, outcome, acceptance
criteria, out of scope, open questions, related issues. Daniel's Accept opens it as an issue with
`status:planned` and `source:human`, by the factory's account; the scheduler moves it into `refining`
within the WIP limit, skipping the idea planner and the plan critic. A draft sized as several tickets
is opened in `status:idea` instead and goes through §3.1a.

### 3.2 Discovered work (agent proposals)
Any agent may output `proposals[]`. Each becomes an issue with `status:proposed`,
`source:agent`. The triage agent (critic model) checks duplicates (search open issues)
and scope against the product plan.
* In scope, risk low/medium, daily cap not exceeded → `planned`.
* Out of scope or expands the product → `needs-human`.
* Duplicate → closed with a link.
Cap: `budgets.yml: proposals_per_day`.

### 3.3 Refinement and critique
* The scheduler (`factory schedule --product P [--apply]`, src/Factory.Core/Plans/Scheduler)
  moves planned tickets into the spec loop (`planned → refining`, by `system` on `picked`), in
  the plan's order, while fewer than `budgets.yml: wip_refining` tickets are in `refining` or
  `critique`. A ticket waits until every ticket it depends on is at least being built (`in-dev`,
  `in-review`, `ready-to-merge`, `merged` or `deployed`; ADR-091); into development, until each is
  `merged` or `deployed`. A `waits_for` issue outside the plan (rendered as "Waits for: #N", ADR-175), like any
  ADR-079 wait, holds both lanes until it is merged or closed. The
  tickets and their dependencies come from the factory's plan records, never from issue text,
  so an issue text can't get itself picked. After them come the issues in no plan that the factory opened
  itself (ADR-056, ADR-064) and those its event log records as accepted by triage or by a human's command,
  whoever opened them (ADR-154). The panel warns about any other planned or ready issue. Each move is an event
  (`stage: schedule`). Without `--apply` it only shows what it would do.
* `factory tick` (ADR-023, ADR-032, ADR-034) drives the loop. One tick runs every product registered in `products/` (ADR-060): each has its own
  part of the loop, and one product's failure or pause leaves the others running, while
  `tick_parallel`, `tick_max`, the daily run limit, the monthly budget and the failure-rate breaker count
  across all of them. From cron every two minutes it first moves the issues
  whose factory PR a human merged to `merged`, then runs the scheduler, then the role that leaves
  each open issue's status (roles marked `tick: true` in `models.yml`): refiner on `refining`,
  spec critic on `critique`, reviewer on `in-review`, and developer on `in-dev`. The developer has
  `tick_max: 2`, so at most two run at once, after the others (ADR-077). Stages on different issues run at once (up
  to `tick_parallel`), one stage per issue at a time; when a stage ends, and every minute, the tick
  looks again and starts what is next. A status label a half-done move lost comes back from the event log
  first (ADR-037). While a product's sandbox doesn't answer or can't reach its proxy, the tick starts nothing on that product and
  pushes once; a run the sandbox cut off uses up no retry (ADR-179). When a stage's agent ends, the processes it
  left running in the sandbox are stopped (ADR-184). A run the provider throttled, or a stage that crashed, runs again after a
  pause; the pause after a throttle doubles with each throttle of the role in a row, up to 8 times the base (ADR-078); a crash is an event and one push (ADR-038). A wait that outlasts the tick (a human, a pause,
  a config problem) goes into the event log once per reason, as `stage: tick`, `outcome: waits` (ADR-041). One tick at a time, within the daily run limit. One stage at a time on an issue: `factory stage` holds the issue's lock, and the tick leaves an issue locked by another process alone (ADR-047). An issue whose last run of that role failed (without `--post`; with it, the issue moves to
  `needs-human` on `no_output`, ADR-046) waits for a human, and so does one whose review approved: it waits for the merge. Each round, for a product
  attention.yml lets merge without Daniel, the merge gate (ADR-035, §3.6).
* The tick's brakes (ADR-040) are code, read from the event log's `cost_usd` and outcomes. At
  `budgets.yml monthly_usd` (all products, one UTC month), or above `circuit_breakers.stage_failure_rate_1h`
  over the last hour, the tick starts no new stage, says why and pushes once. Running stages finish.
  At 80% of the month one push warns. An open issue sitting in one status longer than
  `stalls.status_hours`, or waiting for a human longer than `stalls.human_hours`, pushes once
  per stall. The pushes sent are kept in `brakes.json`, never in the event log.
  `factory stage` itself stops a ticket whose spend since its last budget stop reached
  `per_ticket_usd`, before the gate or model runs: `needs-human` with `flag:budget-exceeded`.
  A stage's comments carry a hidden marker per turn, so a retry (ADR-038) edits its comment
  instead of posting it twice.
* Refiner (model A) writes the spec into the issue: acceptance criteria (Given/When/Then),
  test plan, affected modules, open questions, proposed risk tier
  (`schemas/refined-spec.schema.json`). `factory stage refiner --issue N [--post]` works only on
  an open issue whose one status is `refining`: the statuses a role acts on are the `from` of
  its rows in `transitions.yml`, so the code names no role. Its input is the issue and each
  comment (one untrusted block each, read from GitHub as the factory), the product plan,
  `AGENTS.md`, the file list of main, and the ticket's milestone from the plan record (its goal
  and every ticket with its number, so it doesn't propose another ticket's work). It reads the
  code itself (ADR-042): the executor rebuilds the issue's worktree in the sandbox
  (`~/work/<repo>-<N>`) detached at `origin/main`, and Pi runs there with read-only tools
  (`models.yml tools.read_only`), so each affected area is a path it read. `--post` comments
  the spec, then moves the label (`done` → `critique`; open questions → `needs-human`), then
  records the move. A run's event never records a move; whoever moves the label does, only once GitHub made it.
* The injection gate (ADR-024, ADR-025, ADR-027) runs before every issue stage's model: Jev reads
  everything the model would read except the issue and comments by accounts with write access
  to the repo (the factory's own and the maintainers', asked from GitHub), and answers one typed
  question (attention.yml `stage_input.injection`, a `noul` or a `choice`). Only a clear no (and
  a confident one, when Jev gives a confidence) lets the model run; anything else moves the issue
  to `needs-human` by `system`, flagged `flag:injection-suspected`, and no model sees the input.
  Jev unreachable: nothing runs, nothing moves. A model's own `injection_suspected` is shown as a warning only.
* Spec critic (model B, `factory stage spec_critic --issue N [--post]`) works on an issue in
  `critique`, with the same inputs and the same read-only checkout of main, where it checks the
  spec's paths and testability against the code; the spec it reviews is the refiner's latest comment. It
  returns `approve | changes | escalate` with findings by severity and an optional `risk_raise`
  (`schemas/critique.schema.json`). The verdict is the outcome the move resolves on:
  `approve` → `ready`, `changes` → `refining` (the refiner addresses the findings),
  `escalate` → `needs-human`.
* The loop is bounded: the `critique → refining` row in `transitions.yml` names
  `bound: spec_rounds`, and the factory counts that move in its own event log since a human last
  took the issue out of `needs-human`. The round that reaches `budgets.yml: loops.spec_rounds`
  escalates instead, flagged `flag:budget-exceeded`, with a note saying so; `/answer` starts
  another set of rounds. Loading fails if a `bound` is not a loop in `budgets.yml`.

### 3.4 Development
* The scheduler's second lane moves `ready → in-dev` (by `system` on `picked`) in plan order while
  fewer than `budgets.yml wip_in_dev` tickets are in `in-dev` or `in-review` (ADR-026).
* `factory stage developer --issue N [--post]` works on an issue in `in-dev`. It first waits (exit 3, no event,
  no comment, no move) while an issue it builds on is open and not merged or deployed: an ADR-079 wait or a
  plan `depends_on` ticket; the tick and the panel show the same wait (ADR-155). After the injection
  gate, the executor force-fetches `main` and makes a fresh git worktree at that exact commit, checked, inside the product's sandbox
  (`~/work/<repo>-<N>`, branch `factory/<N>-<slug>`). Pi runs there with the role's tools
  (`models.yml tools.developer`), Pi directly rather than Locus.
* Of the thread, the developer reads the issue, the refiner's latest spec and only what follows
  it from accounts with write access: the critic's verdict, the developer's own comments, the
  latest review and the `/answer`, `/pick` and `/approve` commands (ADR-031). No spec stops the
  run before the gate.
* A run that was cut off (the time limit, the provider, a crash, a restart of the VPS) leaves its changes and notes in
  `~/work/<repo>-<N>.unfinished/` in the sandbox, saved at its end or before the next stage clears the worktree. The next run
  starts clean from `main` and gets them as an untrusted input the gate reads (ADR-149, ADR-178).
* A run after a conflict with `main` starts with the approved PR merged into its worktree, uncommitted, and only resolves
  the conflicts; if the merge can't be made it builds from `main` (ADR-166). So does the run after an `/answer` to a PR the
  gate gave to Daniel over a conflict (ADR-170).
* Order: tests from acceptance criteria first, then implementation, `make check`, commits. The
  model never pushes; its output (`development.schema.json`) is the PR's title, summary, the test
  per acceptance criterion, proposals, and changes it may not make (`protected_changes`).
* The executor checks the work itself: a clean worktree with commits, its own `make check` in the
  sandbox (or the product's shorter `CHECK_BEFORE_CI` while the merge gate waits for CI, ADR-153), a gitleaks scan of the branch's own commits there (pinned image, no network, ADR-036),
  then the commits as a git bundle into its own bare repo, where they must build on
  `main` and touch no `models.yml workspace.protected_paths` (`.github/**`, `factory/**`). Then it
  pushes the branch as `ddagents-ai` and opens the PR (`Closes #N`): `pr_opened` → `in-review`.
  A failed check → `needs-human` by `system` on `checks_failed`, with what failed; nothing is
  pushed. Without `--post` it runs and checks, and pushes and moves nothing.
* The PR's description starts with what this is, in 2-3 sentences, and how the app behaves differently (ADR-172).
  Under that come the database, dependencies and size, read by code, a diagram of the tables, and the developer's diagram of how it works now.
  A later round replaces that block only.
* A ticket with an approved design also shows its screens there, before and after (ADR-173).
  The developer takes them with the factory's camera, and the executor checks them and pushes them to `factory/<N>.screens`, a branch with nothing else.

### 3.4a Design (ADR-063)
* The refiner's spec says `touches_ui`; true labels the issue `area:ui`. In the development lane a
  `ready` ticket with that label goes to `design` (by `system` on `picked_for_design`) until Daniel
  approves its design; `design` counts in `wip_in_dev`.
* `factory stage ux_designer --issue N [--post]` works on an issue in `design`, in a worktree on
  `factory/N-design` from main. After `/answer` the issue's earlier `design/issue-N/` from that branch is
  put back in it first, so the designer edits its own files (ADR-185). It is the only role with an MCP server: Awwwards' lookup tools
  (`models.yml mcp_servers`), pinned in `factory/design` and installed with `npm ci` before each run.
  Its own tools only read and write files. It returns a brief, the references, the tokens and the
  screens, and writes a flat HTML/CSS mockup under `design/issue-N/mockup/`.
* The executor checks the files, writes `brief.md`, `tokens.json` and `tokens.css`, takes full-page
  screenshots at 1440 and 390 px in the pinned Playwright image with no network, commits, scans
  and pushes the branch, and comments `## Design for review` with the screenshots. The move to
  `needs-human` records the commit; `/approve` takes the ticket back to `ready`, and the developer's
  worktree starts with that commit cherry-picked. `--as-status design` runs a trial without `--post`.

### 3.5 Review
* Reviewer is always a different model than the author (`models.yml`): model B, codex (ADR-030).
* `factory stage reviewer --issue N [--post]` works on an issue in `in-review` (`input: pr`): the
  one open PR the factory opened for it (its account, a `factory/<N>-…` branch, a full head SHA).
  Its inputs are the issue's, plus the PR's title and body, its diff (cut at 80,000 characters) and
  its comments, gated like every issue stage. The executor rebuilds `~/work/<repo>-<N>` detached at
  the PR's head; Pi runs there with read-only tools (`models.yml tools.read_only`).
* First the PR's checks (ADR-036). While they run, the review starts anyway once the secret scan passed, if the merge gate
  covers the product and it isn't the loop's last round (ADR-151); otherwise it waits (no model; the tick tries again a
  minute later). CI that fails after the approval goes back to the developer from the merge gate, twice at most. When one failed, no model runs: the failed jobs' log tails go on the PR and the
  issue as `## Review: changes requested`, and the issue moves `in-review → in-dev` like a review's
  `changes`, within `review_rounds`.
* Output `schemas/review.schema.json`: `approve | changes | escalate`, a summary, each acceptance
  criterion with evidence, and two finding lists (spec, standards) with file, line and severity,
  and an optional `risk_raise`. An approval with a blocker or major finding, or a criterion not
  met, is invalid.
* `--post` (only if the PR's head and the issue didn't move during the run) comments the review on
  the PR. `changes` also comments it on the issue and moves `in-review → in-dev`: the developer's
  next round reads it, starts from main again and replaces the PR's branch. Bounded by
  `review_rounds`; the last round escalates with `flag:budget-exceeded`. `escalate` →
  `needs-human`. `approve` moves nothing: the issue waits in `in-review`, and the approval is an
  event with the PR's head commit, for the merge gate (ADR-035).

### 3.6 Merge and deploy gate
Required GitHub checks: `ci / check`, `ci / secrets`, `factory / risk`.
`factory / risk` runs `factory risk` on the PR diff and sets the `risk:*` label to
`max(rule_tier, llm_tier)`.

| Tier | Merge | Deploy |
| --- | --- | --- |
| low | auto-merge | auto deploy to staging, then production after smoke tests |
| medium | auto-merge | staging, then production canary with automatic rollback on error-rate/latency thresholds |
| high | **human `/approve`** | as medium, after approval |

The deploy column is ADR-062 for every tier today: staging, the product's smoke tests against it in the
sandbox, production, its health check, and on failure a rollback and a `type:bug` issue
(`products/<product>/deploy.yml`, Railway). The canary and the SLO-based rollback for medium, and an
`/approve` before production for high, are not built: a high-risk PR reaches main only by Daniel's merge.

Until Phase 4 "auto-merge" is Jev's merge gate (ADR-013, ADR-035), on only for the products
attention.yml lists. After an approving review the tick moves the issue to `ready-to-merge` once
every check on the PR's head passed (a failed check or a conflict → `needs-human`, a conflict also before any check reports: GitHub runs no CI on it). There the gate
checks every brake again (not the factory's repo, the approval is for the head, checks and merge
state, tier `low`/`medium` over every path the diff names, the whole diff fits in Jev's 5 overlapping parts (ADR-156), the daily
limit), then asks Jev; only a clear `no_attention` merges, at the reviewed commit. Anything else
stays in `ready-to-merge` with `attention:needs-human` and a push, for Daniel's merge.
A PR that already lost a conflict goes first: others that change one of its files wait in the gate, for at most two hours
after its last return to development (ADR-170).

### 3.7 Production intake
* Error tracker webhook / poller → fingerprint dedup → issue with `source:production`,
  `type:bug`, stack trace, trace ID link, first/last seen, count.
* Rate limit: `budgets.yml: production_issues_per_hour`.
* Circuit breaker: the same fingerprint reopened after `reopen_limit` fixes → `needs-human`.
* Production text is untrusted: it is quoted in a fenced block and the triage prompt
  says so explicitly (see SECURITY.md).

## 4. Escalations

An escalation is a comment rendered from `schemas/escalation.schema.json`:
one question, 2–4 options, a recommended default, and what happens if no answer
arrives within `escalation_default_after_hours` (only for non-critical questions; high
risk merges never default to yes).
Every output that sends work to a human also gives `brief`: two or three sentences on why it
stopped and what to decide, which the move to needs-human records as the event's `summary` and
`factory ui` shows on the waiting item (ADR-052).
An approving review gives a decision `card` instead ([ADR-141](decisions/ADR-141-decision-card.md)): what
changes, what the spec didn't ask for, dangers, what doesn't work yet, undo, and merge or wait. The panel
shows it on the PR that waits, next to facts from code.

Human answers by commenting on the issue (from the GitHub mobile app):
* `/approve`, `/reject <reason>`, `/answer <text>`, `/pick <n>`, `/rebuild [guidance]`.
Only comments from users listed in the repo variable `FACTORY_HUMANS` are accepted.
Or in `factory ui` (ADR-054): "Talk it through" opens a chat with the `issue_chat` agent (read-only tools in
its own worktree, the issue, its PR and its events assembled by the executor and gated by Jev), which ends
a decision with one proposed command; Apply runs it through the same `CommandHandler` as `human` from the
panel, and the factory comments `## Decided in the factory panel` with the command and its reason.
A wait that takes no words is decided on its card ([ADR-174](decisions/ADR-174-decide-a-wait-with-a-button.md)):
Approve for a finished plan or design, or one button per option of a stage's question (its move's event records
them). A press names the wait it saw, is refused once that changed, and runs through the same `CommandHandler`.
Several waits at once (ADR-080): the panel heads "Waits for you" with a brief from the `inbox_brief` role,
at most five sentences across the products on what needs Daniel, ordered by what unblocks the most work and
cached per set of waits (`inbox/brief.json`; the daily summary sends the same one). "📥 Inbox" opens one chat
with the `inbox_chat` role about every wait (no tools; each issue's title, the page's sentence and its newest
comments, gated by Jev), which may propose several decisions, one per issue; each Apply, and Apply all, runs
through the issue chat's path above, issue by issue.
A command on the factory's own PR (branch `factory/N-…` in the repo, not a fork) applies to issue N,
and the factory replies on the PR with the outcome (ADR-039).
A command that moved a label wakes the tick at once in the background, so the next stage starts
within seconds; the tick's lock keeps it to one tick (ADR-041).

`factory command` (src/Factory.Core/Commands) applies them, in this order:
* A command is the first non-blank line of the comment, from its first column. A quoted, indented
  or mid-text command isn't one. `/approve` takes no text: an approval with conditions is an
  `/answer`. `/reject` needs a reason, `/pick` an option number (1–4).
* Comments from anyone not in `FACTORY_HUMANS` are ignored without a reply or a log line.
* The issue's labels are read from GitHub at that moment: exactly one, `status:needs-human`.
  The one exception is `/rebuild [guidance]` (ADR-158), which acts only on `status:ready-to-merge`: a PR
  the merge gate holds (for example after its two conflict rebuilds) goes to `in-dev` by the
  `ready-to-merge → in-dev` human row of `transitions.yml`, `attention:needs-human` is removed in the same
  edit, and its `command`/`rebuild` event starts the conflict-rebuild count (and every other
  `OutcomesSinceHuman` count) again. Its guidance is read by the developer like an `/answer`.
* A plan the factory posted (its record exists) takes `/approve`, which builds it (§3.1), or
  `/reject`; `/answer` and `/pick` are refused there.
* Otherwise the target comes from `transitions.yml` and the escalation's origin. The origin is the
  `from_status` the factory logged when the issue went into needs-human. Without an origin, only
  `/reject` works.
  After the spec critic escalated (origin `critique`), `/approve` accepts the spec as it is
  (`ready`) and `/answer` sends it back to `refining`.
* Only then the label moves, an event (`stage: command`, the author, from/to status) is appended,
  and a short reply names the move. Replies never quote the comment. Neither does the log: the
  answer stays on the issue for the next stage to read.

The product repo's `factory-commands.yml` (from `templates/product-repo`) calls it on the
`factory` runner for new comments (`created` only) whose author is in `FACTORY_HUMANS`. It
checks nothing out, has no `GITHUB_TOKEN` rights, passes the comment on stdin, and names the
event's repo with `--repo`: the CLI refuses a repo that isn't the product's main repo. Runs for
one issue wait for each other, but GitHub keeps only one waiting run per issue, so a third
command posted while one runs and another waits cancels the waiting one.

## 5. Visibility

| Question | Where |
| --- | --- |
| All of it in one place, and pause, run now, stop | `factory ui` on the VPS through an SSH tunnel or the tailnet (ADR-043, ADR-049; every product, with a switcher, ADR-060) |
| What does this issue need from me, and what do I decide? | `factory ui`: the buttons on the wait (ADR-174), or Talk it through, then Apply (ADR-054) |
| What needs me across the products, and can I decide several at once? | `factory ui`: the brief above "Waits for you", and "📥 Inbox": one chat, an Apply per decision and Apply all (ADR-080) |
| I want to speak instead of type | 🎤 beside each chat's box: the browser transcribes into the box, you send (ADR-065) |
| I have a new idea for a product | `factory ui`: New idea opens the agent; Accept sends the draft to refinement (ADR-064). "Write it yourself" opens the plain form: planned, critiqued, then `/approve` (ADR-061) |
| What is happening right now? | GitHub Projects board grouped by `status:*` |
| What is the agent doing this minute? | `factory watch` on the VPS (Pi's events per run, live) |
| Is the factory healthy and what does it cost? | Grafana dashboard "Factory" |
| What exactly did the model do in this step? | Langfuse trace linked from the issue comment |
| Which instructions and settings did a run have? | The event's `revision` and `factory revision --role R` (ADR-041) |
| Why is an agent stuck? | herdr session on the VPS (`herdr --remote`) |
| What needs me? | ntfy push + Projects view filtered to `status:needs-human` |
| What keeps going wrong in the factory itself? | `friction` issues in this repo from `factory judge`, the panel's "The factory's own friction" and the daily summary (ADR-057) |
| How well does the factory work, and did a change help? | `factory metrics` and the panel's "How well it works": its numbers per product and for the whole factory, this week and the week before, each with its sample and definition (ADR-083); required plan and design approvals are counted apart from the tickets that needed Daniel, never judged ([ADR-128](decisions/ADR-128-separate-required-approvals.md)); the judge files a product's number past friction.yml's limits as friction (ADR-084) |
| How long until the open tickets are done? | The panel's first figure: a p50–p75 range in wall-clock hours from the last 30 days of merges and budgets.yml's lane limits, your part included; tickets held by an issue no lane works on are named, not counted ([ADR-180](decisions/ADR-180-time-left-is-wall-clock.md)) |
| Fallback provider | models.yml `fallback`: a judge whose provider hit its usage limit runs on the fallback, recorded as `fallback_from`; the merge gate holds an approval given on it (ADR-085) |
| Known limit reset | A provider that names its reset date when it refuses a run comes last in pools and fallbacks until then, asked again once a day; the panel shows the date (ADR-152) |

## 6. Data flow of one stage run

```
factory-tick.yml (schedule) on the self-hosted runner (one tick at a time)
  → factory tick: record human merges, scheduler, then per open issue whose status a tick role leaves
    → factory stage <name> --issue N --post
        1. load config + prompt + schema, and the role's skills that the issue's labels choose
           (ADR-028); common rules, role, skills and schema come before any input, a prefix the provider can cache
        2. fetch issue/PR via gh (read-only token)
        2a. a ticket whose spend reached per_ticket_usd goes to needs-human here, before any model (ADR-040)
        3. wrap all fetched text as untrusted data; the injection gate (Jev, ADR-024) reads it all
           first, and only a clear no lets the model run
        4. run agent CLI in sandbox with stage-specific allowed tools and budget
        5. validate structured output against schema (invalid → retry once → needs-human)
        6. post comment (or, on a retry in the same turn, edit the marked one), set labels (write token scoped to issues/PRs only)
        7. append event (events.jsonl + OTel span) with cost, tokens, duration, outcome
           and the run's record: its job id, who started it, its Revision, the factory's commit and Pi's
           version (ADR-041); the same record heads the run's file and the trace's metadata
```
