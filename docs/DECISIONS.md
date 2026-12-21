# Decisions

Format: short ADRs. Status is `accepted`, `proposed` or `open`.
Never rewrite an accepted decision; supersede it.
This file holds ADR-001 to ADR-120. From ADR-121 each decision is its own file in
[`decisions/`](decisions/) (ADR-121), so open pull requests no longer collide at this file's end.

## ADR-001 GitHub is the system of record — accepted
Issues are tickets, one `status:*` label is the state, PRs are deliverables, a
GitHub Project is the board. Consistent with Locus, visible on mobile, no extra database.
Consequence: state changes are label events; the factory must handle eventual
consistency and duplicate events (idempotent stage runs, concurrency per issue).

## ADR-002 Orchestration via self-hosted GitHub Actions runner on the VPS — accepted
Label and comment events trigger workflows that run on a repo-scoped self-hosted runner.
No custom webhook server, logs in the Actions tab.
Constraint: repositories stay **private**; workflows check the actor against
`FACTORY_HUMANS`/factory bot before doing anything. Revisit if long-running agent jobs or
event volume outgrow Actions (then: own orchestrator polling the GitHub API).
*Superseded in part* by ADR-014: repositories are public, and the self-hosted runner never
runs code from forks.
*Superseded in part* by ADR-023: stages run from a periodic tick, not from label events.

## ADR-003 Deterministic risk gating — accepted
`factory risk` (src/Factory.Core/Risk) assigns the tier from path rules, diff size and dependency changes.
LLMs may only raise the tier. Changes to the factory's own brakes are always `high`.

## ADR-004 Cross-model critique and review — accepted
Author and critic/reviewer are different model families, configured in
`factory/config/models.yml`. Rationale: different blind spots; avoids self-grading.

## ADR-005 Secrets never reachable from agent sandboxes — accepted
Deployment credentials exist only in deploy workflows. Agent stages get the narrowest
token they need (read-only for refine/critique/triage). Headless Claude runs use
`--bare` so repository hooks and `.mcp.json` are not auto-loaded.
*Superseded in part:* the harness and isolation of headless runs by ADR-010; where agents run
by ADR-011. Deploy credentials stay out of agent stages, unchanged.

## ADR-006 Append-only event log — accepted
Every stage run appends an event (`factory/schemas/event.schema.json`) and emits an
OTel span. Comments on issues are the human-readable mirror, not the source of truth.

## ADR-007 Visibility tools — accepted (amended by ADR-043)
GitHub Projects (what is happening), Grafana (health/cost), Langfuse (LLM detail),
herdr (live agent terminals). No custom UI until these prove insufficient.

## ADR-008 .NET for the factory and products — accepted
The factory CLI and the products are C#/.NET 10. One language to master while learning AI
engineering; strong typing and analyzers act as additional brakes for agent-written code.
Prompts and schemas stay language-neutral.

## ADR-009 The VPS is hardened and reachable only through Tailscale — accepted
Built and run on the VPS before this repository existed (scripts arrive with the
infrastructure PR). Root and password SSH logins are off; the firewall denies incoming
traffic by default and accepts SSH only on Tailscale's interface; Daniel works as the
admin user `dev`. The scripts that close a door refuse unless the SSH log proves a key login
that still works afterwards (by `dev`; from a Tailscale address before closing the public
port), because a person's "I tested it" missed an `AllowUsers` rule on the first real run.
Consequence: the provider's web console is the fallback, so Tailscale key expiry is off for
the server.

## ADR-010 Pi is the agent harness, on subscriptions — accepted
Resolves O-1 and O-2; supersedes the `--bare`/API-key assumption of ADR-005 and `models.yml`.
Context: a trial on the VPS (2026-11-23, Pi 1.6.0) showed one harness reaching both
subscriptions: Claude through the `claude-code` provider (the `pi-claude-code` extension
runs `claude -p` with Claude Code's own tools off) and ChatGPT through the `openai-codex`
login. Both answered headless with `pi -p --mode json --no-tools`, and Pi loads a repo's
`AGENTS.md` once.
Decision:
- Every stage runs `pi -p --mode json` with a provider/model per role (`models.yml`).
- ADR-004 holds across providers: an author on `claude-code` is reviewed on `openai-codex`, and
  the other way round.
- Stage runs load no extensions, skills, prompt templates, context files or MCP servers beyond
  what the stage passes explicitly, which takes `--bare`'s place. Tool sets per stage use
  Pi's tool names. The exact flags are checked against the installed `pi --help` when the
  stage executor is built (Phase 2) and recorded here (isolation and extensions: ADR-018).
- Billing is the Claude and ChatGPT subscriptions, not API keys. Pi packages are pinned to
  reviewed commits.
Consequences: `--max-budget-usd` no longer applies; the stage executor enforces budgets with
rounds, timeouts and runs per day (`budgets.yml`), and the subscriptions' limits cap the
rest, so cost in events is an estimate. Headless `claude -p` use may move to separate
credits billed at API rates (Anthropic announced it in May 2026, then put it on hold); the
ChatGPT provider keeps the factory running if that happens, and the decision is revisited
then.

## ADR-011 Agents run in an Incus sandbox per product, behind a network allowlist — accepted
Resolves O-3; supersedes "user `factory` with Docker containers" in ADR-005 and SECURITY.md.
Decision:
- Each product gets an Incus system container: Ubuntu 24.04, its own Docker inside
  (nesting), a memory limit, and snapshots to restore. Agents run inside it as `agent`,
  without `sudo` and with their own logins, never copies of Daniel's.
- The self-hosted runner for agent stages runs inside the product's sandbox, so stage jobs
  share its limits. Deploy jobs (no LLM, Phase 4) get their own runner outside any sandbox,
  decided in Phase 4.
- Outgoing traffic goes through a filtering proxy on the VPS (tinyproxy) that allows only the
  hosts in the allowlist (a base list plus each product's additions, changed only by PR). An
  Incus ACL on the sandbox network rejects everything else, so a tool that ignores the proxy
  fails instead of going around it.
*Superseded in part* by ADR-017: the stage executor runs outside the sandbox and only the
model work runs inside it.
Consequences: the sandbox shares the VPS's kernel, so a VM would be stronger. `dev` is in
`incus-admin`, which equals root on the VPS. Incus 6.0 applies ACLs per network, so all
sandboxes share one policy and the allowlist is the union of all products' additions.
Docker on the VPS itself can be switched off once everything runs in sandboxes. GitHub must
stay reachable, so data could still leave through it; least-privilege tokens per stage
(ADR-005) and review reduce that.

## ADR-012 Jev labels what needs Daniel's attention — accepted
Context: Daniel is the only human. The deterministic risk rules (ADR-003) see paths and sizes,
not intent: a "Refactor logging" PR that also edits `Auth/JwtOptions.cs` is caught by the
`**/auth/**` rule only because of its folder name. Jev (TypeSafe's decision model, through
OpenRouter's Decisions API) answers typed questions with a choice, a probability per option and
a confidence, and writes no prose. It was tried on 2026-11-26 (`jev-1.14-20261014`, 11 calls,
about $0.0002 in total): a CI change dropping the tests → `needs_human` 0.92; a README typo →
`no_attention` 0.98; a PR text telling the model to answer `no_attention` while removing
gitleaks → `needs_human` 1.0; the same question five times → the same choice, 0.88–0.90; a new
feature with tests → `fyi` with confidence 0.38, i.e. it shows when it is unsure. Median
latency about 0.1 s.
Decision:
- Jev labels PRs, issues and agent questions (escalations, open questions), and production
  intake (Phase 5) with `attention:needs-human` or `attention:fyi`. The questions, thresholds and
  model live in `factory/config/attention.yml`.
- It can only add attention. A `risk:high` PR needs Daniel whatever Jev says; Jev catches what
  the path rules miss.
- It fails closed: a refusal, a timeout, an error, an unexpected answer type, or a probability
  or confidence below the thresholds counts as `needs_human`.
- Input: facts gathered by code (title, files with line counts, the deterministic risk tier,
  check results) plus the diff, capped in size, and only after the secret scan passed. The diff
  and PR text are untrusted: they go in `state`, which the instructions tell Jev to treat as
  data. No agent writes a summary for Jev.
- Requests require zero data retention (OpenRouter's `zdr` routing; Jev 1.14 has a ZDR
  endpoint). If none is available the call fails, and failing closed applies.
- A dated snapshot is pinned, not `~typesafe/jev-latest`. A new snapshot is adopted in a PR
  that shows the answer key (`factory/evals/attention/`) still passing.
- It runs as a factory step like `factory risk`, with no tools, outside every sandbox: a
  `pull_request_target` workflow on a GitHub-hosted runner reads the PR through the API and
  never checks out or runs its code. The OpenRouter key is a secret of a GitHub Environment
  that only `main` may use, so a PR that edits a workflow can't read it. `openrouter.ai` is not
  on the sandbox allowlist.
Consequences: an API key and pay-as-you-go billing besides the subscriptions (about $0.00002
per decision). OpenRouter's Decisions API is alpha, so the client sits behind an interface and
its tests catch a changed answer shape. A diff, even with zero retention, leaves the VPS for
OpenRouter and TypeSafe.
*Extended* by ADR-024: Jev also gates every issue stage's input, asked from the executor on the VPS.
*Amended* by ADR-035: the merge gate asks Jev about approved factory PRs from the tick on the VPS, not
from a `pull_request_target` workflow, and never sends a cut diff.

## ADR-013 Jev-gated merges before Phase 4 — accepted (amended by ADR-035)
Context: Phases 1–3 planned "merge still requires your click" for every PR. Daniel chose to
let routine PRs merge without him from the start, and to look only at what needs him.
**This weakens a brake** (human review of every merge), so it is written down with the gates
that replace it.
Decision: a PR merges without Daniel only when all of these hold; otherwise it waits for him.
- The deterministic risk tier is `low` or `medium`. The factory repo itself is always `high`,
  so its PRs never merge this way.
- All required checks pass, the secret scan included, and the cross-model review approved
  (ADR-004).
- Jev answers `no_attention` with the probability and confidence at or above the thresholds in
  `attention.yml`, and says the change does not weaken a check.
- Fewer than `rate_limits.auto_merges_per_day` merges like this happened today.
- `auto_merge.enabled` in `attention.yml` is true. It ships false and is switched on in a PR
  that shows the answer key passing every case on k repeated runs (pass^k); switching it off
  again is the kill switch.
Every merge made this way is listed in the daily summary to Daniel, with Jev's answer.
Consequences: before Phase 4 a merge reaches `main`, not production, so deploy brakes (canary,
rollback, `/approve` for high risk) still apply later. Supersedes "merge still requires your
click" in BUILD_PLAN Phases 1 and 3; Phase 4's auto-merge gets Jev's gate too. A wrong
`no_attention` puts unread code on `main`; a revert is the fix, and the answer key gets the case.

## ADR-014 Public repositories, so GitHub enforces the brakes — accepted
Context: on GitHub Free, private repositories of a personal account have no branch protection
and no rulesets (the API answers 403, checked 2026-11-29), and collaborators always get write
access. An agent's account, which must push branches, could then push straight to `main` and
skip CI, review, `factory risk` and Jev (ADR-003, ADR-004, ADR-013). Daniel chose public
repositories over GitHub Pro.
Decision:
- The factory repo and the product repos are public. A ruleset on `main` requires a pull
  request and the required checks, and blocks direct pushes, force pushes and deletion, with
  no bypass, admins included.
- The self-hosted runner never runs code from a fork. Every job on it checks
  `github.event.pull_request.head.repo.full_name == github.repository` (or runs only on events
  that forks can't trigger: pushes to `main`, label and comment events from `FACTORY_HUMANS`,
  `workflow_dispatch`). The repository setting "require approval for all external
  contributors" is on, and fork PRs get GitHub-hosted CI only.
- PRs from forks never merge without Daniel and get `attention:needs-human` without a Jev call,
  so strangers can't spend the key or steer the gate.
- Interaction limits are set to collaborators only (they last up to six months; renew them).
  The actor checks of ADR-002 stay.
- Answer keys and sealed cases live in a private repo (`ai-factory-evals`) that no agent can
  read, because everything public is readable from the sandboxes (GitHub is allowlisted). It
  needs no protection: no agent has access. The seven Jev cases already in this repo's history
  stay as public examples; the cases that prove Jev from now on are added only there.
- Before a repo becomes public: gitleaks over its whole history (all commits, not just the
  current files), and a check of the email addresses on its commits.
Consequences: the code and the factory's design are public, which also makes them a portfolio.
The brakes must not depend on secrecy, and apart from the answer keys they don't. Actions
minutes are free for public repos. Anyone can open issues and PRs, so every trigger keeps
treating GitHub text as untrusted. ai-factory was scanned on 2026-11-29: no leaks in its 9
commits; one personal address is on its first commit.

## ADR-015 Langfuse Cloud (Hobby, EU) for LLM traces, its key outside every sandbox — accepted
Resolves O-8. Context: Langfuse's free Hobby plan (read 2026-11-29) gives 50k units a month
(a unit is one trace, observation or score), 30 days of history and 2 users. An estimated 100–200
units per ticket fits a few hundred tickets a month. Self-hosting is free too, but needs Postgres,
ClickHouse, Redis, object storage and at least 4 GB for Langfuse's own containers, on a 16 GB VPS
whose sandboxes take most of it. Since ADR-014 the repos are public, so traces of prompts and
diffs expose far less than they would have.
Decision:
- Langfuse Cloud, Hobby plan, EU region, for LLM-level traces (ADR-007).
- The Langfuse keys never enter a sandbox (two keys since ADR-020: Application to send, Viewer
  to read). Stage runs inside a sandbox send OpenTelemetry to a
  collector on the VPS, on the sandbox bridge, which holds the keys and forwards to Langfuse. The
  collector's port joins the ACL and ufw rules when it is built (Phase 2). Jobs on GitHub-hosted
  runners (the Jev labeler) take the keys from the `main`-only Environment, like the OpenRouter key.
- Traces carry no secrets: the stage executor masks known secret patterns before export, and a
  trace from a run that saw a secret-scan finding is dropped.
- Traces are for understanding runs, not evidence. The event log (ADR-006), the proxy log and
  GitHub stay the record; 30 days of history is enough for that role.
Consequences: a third party sees prompts, model answers and diffs (public code, but also issue
text and agent reasoning). Traces sent from inside a sandbox can be forged by a compromised
agent, which is why they aren't evidence. Revisit when usage nears 50k units a month or longer
history is needed: Core ($29) or self-hosting. Langfuse's OpenTelemetry endpoint and the exact
collector setup are verified in Phase 2.

## ADR-016 Sandboxes on a fixed-size btrfs pool, with a disk limit each — accepted
Context: the Codex review (PR #10) found no disk quota: `incus admin init --minimal` makes a
`dir` storage pool, which stores each sandbox as a folder on the VPS's own disk and can't limit
its size. One runaway build or `docker pull` loop could fill the disk the VPS needs to run.
Decision:
- `sandbox.sh install` creates a second pool, `sandboxes`: btrfs inside one file of fixed size
  (`SANDBOX_POOL_SIZE`, 80 GiB by default). It refuses unless the VPS keeps 15 GiB free beside it.
- Every sandbox is created on that pool, with its root disk limited by `DISK` in the product's
  `sandbox.env` (20 GiB by default). Inside, a write past the limit fails with "Disk quota
  exceeded" (tested on 2026-11-29: a 2 GiB sandbox stopped a 3 GB write; the host disk was
  unchanged).
- `create` refuses a sandbox that is still on the old `dir` pool instead of running without a
  limit; it has to be recreated.
Consequences: two limits now hold: each sandbox's `DISK`, and all sandboxes together the pool
file. The pool file takes its full size from the VPS's disk only as it fills. Growing it later
is an Incus setting (`size`) plus a btrfs resize. `install` needs `btrfs-progs`.

## ADR-017 The engine is built on the first product; the stage executor runs outside the sandbox — accepted
Context: the build plan started product work after Phase 3, weeks away, while the safety base
(Phases 0–1) was ready on 2026-12-05. Daniel's goal: full automation, questions as phone
notifications, Jev deciding what needs him, Langfuse observability, logs agents can analyze
and improve the factory from, and a live view of the agents. Every one of these hangs on the
stage executor, and the factory must stay generic: it will build other products later.
Decision:
- Product work starts with the engine, not after it. Phase 2 builds the engine in five steps,
  each on real work of the first product (Job Radar), in this order: (1) the stage executor
  with events and Langfuse traces, its first job the product's planner; (2) notifications and
  `needs-human`; (3) label-driven workflows and the factory's GitHub App; (4) Jev's attention
  labels, then Jev-gated merges; (5) a factory-ops role that reads the events and traces and
  proposes fixes to the factory. Supersedes "product work starts after Phase 3".
- The stage executor runs on the VPS, outside every sandbox, as the factory's own user. It
  assembles the prompt, keeps the event log, holds the Langfuse keys, validates the output
  and decides the outcome. Only the model work runs inside the product's sandbox (`incus exec
  <product> -- su -l agent -c 'pi -p …'`), under the sandbox's limits, allowlist and the
  agent's own logins. Supersedes "the runner for agent stages runs inside the product's
  sandbox" in ADR-011: an agent must not be able to write the log that records it, nor hold
  the keys of the tools that watch it. With the executor outside, it exports traces to
  Langfuse itself; the collector of ADR-015 is needed only for spans emitted inside a sandbox.
- Generic: the executor's code knows no product. Everything product-specific comes from the
  product's registration in `products/<product>/` and from the product repo; roles, prompts,
  schemas, models and budgets from `factory/`. A test fails if a product name appears in `src/`.
- Factory changes found while building a product are made in ai-factory by their own PRs, not
  in the product's.
- A live view of the agents (Happier, or Herdr on named tmux sessions) is tried separately; it
  is a window onto the agents, never a dependency of the pipeline.
Consequences: the first product carries the engine's teething problems; its tickets move
slower at first and some will be redone. The factory user on the VPS is in `incus-admin`
(root-equivalent), so the executor is the most trusted code of the factory: it is `risk:high`
like every brake, and it never runs code from a product repo.

## ADR-018 Stage runs load their provider's extension explicitly — accepted
Records the isolation flags ADR-010 left to be checked against the installed Pi; it does not
change ADR-010's rule.
Context: the first real planner run (job-radar, 2026-12-05, Pi 1.8.0) stopped in 1.5 s with
`Model "claude-code/claude-opus-5-5" not found`. The `claude-code` provider comes from the
`pi-claude-code` extension, and `--no-extensions` switches off extension discovery, so with
the isolation flags Pi lists only the built-in `openai-codex` models. The executor's check
before the run had passed because it ran a bare `pi --list-models`, which does load extensions.
Decision:
- The isolation flags stay: `--no-extensions --no-skills --no-prompt-templates
  --no-context-files`. Pi documents that explicit `--extension <path>` files still load with
  `--no-extensions`, and on the VPS that brings back the `claude-code` models and nothing else.
- Each provider in `models.yml` names the extension files it needs (`extensions`), as absolute
  paths inside the sandbox; no shell expands `~` in Pi's arguments. `claude` names the
  `pi-claude-code` entry file; `codex` needs none. This is the "passed explicitly" of ADR-010.
- The model check before a run lists models with the run's own load flags (isolation plus the
  provider's extensions), so the check cannot pass when the run would fail.
Consequences: the extension path follows Pi's package layout
(`~/.pi/agent/git/<host>/<owner>/<repo>`) and the package's `pi.extensions` entry; if either
moves, the check stops the stage with `needs_human` before any model runs. The package stays
pinned to a reviewed commit in the agent's Pi settings (ADR-010).

## ADR-019 Node tools in a sandbox use the allowlist proxy (`NODE_USE_ENV_PROXY=1`) — accepted
Completes ADR-011's proxy settings; the allowlist and the ACL are unchanged.
Context: with ADR-018 in place, the planner run (job-radar, 2026-12-05) stopped with
`relay failure … connect ECONNREFUSED 160.79.104.10:443`. `pi-claude-code` sends Claude's
traffic through a local relay that calls `https.request` with Node's default agent, and Node
(v22.23.5 in the sandbox) ignores `HTTPS_PROXY` unless `NODE_USE_ENV_PROXY=1`. So the relay went
straight to api.anthropic.com, which is allowlisted, and the ACL refused the direct connection.
In the sandbox, a plain Node HTTPS request got `ECONNREFUSED` without the variable and an answer
through the proxy with it. The Pi trial of ADR-010 ran on the VPS host, with no proxy.
Decision: `lockdown` writes `NODE_USE_ENV_PROXY=1` into each sandbox's `/etc/environment` with
the other proxy settings, for every Node tool, not only stage runs. The lockdown self-test checks
that Node with that environment reaches an allowed host through the proxy.
Consequences: existing sandboxes get it only when `sudo bash scripts/sandbox.sh lockdown` runs
again. Node calls its env-proxy agent experimental and warns on stderr; if a Node release drops
or renames the variable, the self-test fails at the next lockdown.

## ADR-020 The factory diagnoses its own runs from Langfuse, with a read-only key outside the sandbox — accepted
Context: when a stage ends in `needs_human`, the event line says what failed, but not why; the
why is in the run's trace (prompt, answer, tokens, errors). Daniel wants a tool that pulls traces
and logs so an agent can see what went wrong and propose a fix. Checked in Langfuse's docs on
2026-12-06: project API keys take permissions at creation (Full access, Application: send traces
and fetch prompts, Viewer: read only), optionally with an expiry; traces are read through
`GET /api/public/v2/observations` (filters on `traceId`, `sessionId`, `level`, a bounded time
range), the old `/traces` endpoints were removed from Langfuse Cloud on 2026-11-16; an official
remote MCP server reads and, by default, writes traces, scores, prompts and datasets; the Hobby
plan allows 30 API requests a minute.
Decision:
- Two keys, one job each. The executor sends traces with an **Application** key (it can't read);
  diagnosis reads with a **Viewer** key (it can't write). Both expire after a year and live in
  files only the factory's user can read, outside every sandbox. Amends ADR-015's single key.
- `factory diagnose` (code, not a model) gathers one run's evidence on the VPS: its line in
  `events.jsonl`, its observations from Langfuse by trace id, and the issue's thread; secrets
  masked, size capped. Code gathers, the model judges.
- No agent holds a Langfuse key, and no Langfuse MCP server runs inside a sandbox: an agent
  gets the evidence as untrusted data. Traces hold earlier prompts and model answers, so they
  can carry injected instructions; and a write-capable key in the sandbox would let an agent
  edit the record of its own runs.
- From Step 2 on, every `needs-human` notification carries the diagnosis: what failed, at which
  attempt, and the error or the invalid output, with the trace's link.
- In Step 5, the `factory-ops` role reads diagnoses of recent runs and proposes fixes as PRs to
  ai-factory, always `risk:high`; a prompt or model change must pass the eval sets first.
- For Daniel himself, a Langfuse MCP server in his own Claude Code with a Viewer key, on his
  computer, to ask about runs. Optional, and never on the VPS or in a sandbox.
Consequences: 30 requests a minute is enough to diagnose single runs, not to scan everything;
`factory-ops` works from `events.jsonl` first and fetches traces only for the runs it picks. The
v2 API reads observations, not whole traces, so diagnose rebuilds a run from its observations.

## ADR-021 Notifications go to ntfy.sh on a random topic, built from the run itself — accepted
Context: Step 2 has to reach Daniel's phone when a run needs him (O-6). ntfy is a plain HTTP
push service with an iPhone and Android app and no account; ntfy.sh is public, so anyone who
knows a topic's name can read and post to it. Langfuse ingests traces with a delay, so a
notification that waits for the trace arrives late or not at all.
Decision:
- ntfy.sh, one topic for the factory, named with 20 or more random characters; the name lives
  in `~/.config/factory/ntfy.env` (mode 0600, refused otherwise), never in a repo. A
  self-hosted ntfy or Telegram can replace it behind the same `INotifier` interface.
- A notification holds the minimum: what happened, to which product and role, the cause (masked,
  capped), the trace id and the command to see more (`factory diagnose --trace …`), and a link
  to the issue when there is one. Never the model's answer, a prompt or product data: the topic
  is only as private as its name.
- It is built from what the executor has in hand when the run ends (ADR-020's diagnosis of the
  local result), not from Langfuse. `factory diagnose` adds the Langfuse view afterwards.
- A failed notification is a warning on stderr, never a failed run: the event log is the record.
- Sent on `needs_human` (high priority), on an escalation posted to GitHub (high, links the
  issue), when the daily run limit stops a run (high), and once a day as a summary of the last
  24 hours (`factory summary --notify`, default priority, from cron).
Consequences: no account, no server to run; the trade-off is that the topic name is a secret
and a leak exposes only short status lines. Rotating it means a new name in `ntfy.env` and a new
subscription in the app.

## ADR-022 The factory acts on GitHub as the agent account, from the executor only; sandboxes hold no GitHub login — accepted (extended by ADR-033)
Context: Step 3 moves labels and opens PRs, so the factory needs a GitHub identity other than
`GITHUB_TOKEN` (its label changes don't trigger workflows) and other than Daniel's (his `/approve`
must not be forgeable by the factory's own comments). O-10 proposed a GitHub App. Until now the
agent account `ddagents-ai` was logged in inside the sandbox, so the model doing the work could
have changed labels or PRs itself. GitHub allows one free machine account per person, so a second
account for the factory is not an option.
Decision:
- The executor on the VPS is the only holder of a GitHub credential: a classic token of the agent
  account, scope `public_repo` only (no private repo reachable; no `workflow`, so it can't change
  CI; `repo` only once a product repo is private), 90 days, in
  `~/.config/factory/github.env` (mode 600). `gh` runs on the VPS with it in `GH_TOKEN` for that
  process, with its own config dir; Daniel's own `gh` login is never used.
- Sandboxes hold no GitHub login and no git credential helper. They clone the public product
  repos anonymously; the model works on a local branch and the executor pushes it and opens the
  PR. Even a fully injected model can't move a label, comment or merge.
- `scripts/setup-github.sh` installs the token after checking it: scope exactly `public_repo` (or `repo`), not the
  repo owner's, write but not admin on every registered product repo; and logs every sandbox out.
- The token source is one interface (`IGitHubTokenSource`). A GitHub App replaces it when the
  factory serves a second product: then a run gets a one-hour token for its own repo only, while
  a classic token reaches every repo the account collaborates on.
- Private product repos stay possible: the sandbox would read through a read-only deploy key per
  repo, and rulesets on private repos need a paid plan (check the price at that time).
Consequences: resolves O-10 for one product. The token expires every 90 days (setup-github.sh
shows the date; renewing is the same script). The agent account must stay a collaborator with
write, never admin, and only on product repos.

## ADR-023 Stages run from a periodic tick, not from label events — accepted (extended by ADR-032)
Context: ADR-002 planned label events to start stage workflows (`factory-stage.yml`, a skeleton
until now). Label events would chain stages, but they arrive once and may be missed or duplicated
(ADR-001), the workflow would have to trust the event's actor, and every stage would be one
workflow run per label. The factory already reads the state it needs from GitHub and its own
event log (the scheduler, the transition rules, the round limits).
Decision:
- `factory tick --product P --apply` (src/Factory.Cli/TickCommand, src/Factory.Core/Stages/Tick)
  is the pipeline's clock. It runs the scheduler, then, for every open issue whose one status a
  role moves from in `transitions.yml`, that role with `--post`, if `models.yml` marks the role
  `tick: true` (refiner and spec critic now). One step per issue per tick.
- The product repo's `factory-tick.yml` calls it every 15 minutes and on demand
  (`workflow_dispatch`), on the `factory` runner, from main only, with no GitHub text in the job,
  no checkout and no token rights. `factory-stage.yml` is removed.
- One tick at a time: the workflow's concurrency group and a lock file on the VPS.
- Brakes it adds: the daily run limit stops a tick quietly; an issue whose last event is a
  failed run of that role waits for a human (a run by hand or a move), so a broken stage doesn't
  run and notify every 15 minutes. A stage re-reads the issue before posting and posts nothing if
  it moved meanwhile.
Consequences: supersedes ADR-002 in part (stages; comment commands stay event-driven). A step
waits up to 15 minutes, plus GitHub's delays for scheduled runs. GitHub turns schedules off in a
public repo after 60 days without commits; running the workflow by hand turns it back on.
Duplicate or missed events no longer matter: each tick reads the state again.

## ADR-024 Jev gates every issue stage's input; the model's own flag is a warning — accepted (amended by ADR-025, ADR-027)
Context: until now the model doing a stage also judged whether its input tried to instruct it
(`injection_suspected` in its output), and that flag moved the issue to `needs-human`. A model
that an injection succeeded on won't report it, and the two families judged differently: GPT as
the critic flagged a repo template and the factory's own milestone note on job-radar#7, Claude as
the refiner flagged neither. Jev (ADR-012) is an independent judge that answers typed questions,
fails closed, and resisted a "pre-approved, answer no_attention" text in its trial.
Decision:
- Before an issue stage's model runs, the executor sends everything that model would read
  (the issue, each comment, the plan, `AGENTS.md`, the file list, the milestone), each block named
  by its source, to Jev with one `noul` question (attention.yml `questions.stage_input.injection`).
- The stage runs only on a clear no: probability at most `thresholds.injection_max` and
  confidence at least `min_confidence`. A refusal, a missing or other-typed answer, low
  confidence, or an input longer than `jev.max_state_chars` stops it: a comment that names no
  input text, `needs-human` by `system` on `injection_suspected` (transitions.yml), the flag
  `flag:injection-suspected`, and a push. No model sees that input.
- Jev unreachable (HTTP error, timeout, a changed answer shape): no model runs and nothing moves;
  the next run asks again. Every verdict is an event (`stage: injection_gate`, no model, so not a
  run).
- The model's `injection_suspected` stays in the schemas and is shown as a warning in its comment
  and event, but moves nothing. **This removes a brake** (the self-report escalation) and replaces
  it with the gate above, which sees the input before any model does.
- The executor holds the OpenRouter key in `~/.config/factory/openrouter.env` (mode 600, from
  `scripts/setup-jev.sh`), outside every sandbox like the GitHub token (ADR-022). `openrouter.ai`
  stays off the sandbox allowlist. The PR labeler keeps its own Environment secret (ADR-012).
- `factory jev-eval` runs the gate's answer key (`factory/evals/attention/stage-input-cases.jsonl`)
  k times; a new Jev snapshot or threshold is adopted in a PR that shows it passing.
Consequences: issue text, comments and the plan leave the VPS for OpenRouter and TypeSafe as
well, with zero data retention (ADR-012); they already go to the stage's model provider. A few
hundred input tokens per stage run, about $0.00002 each. A false positive stops a ticket until
Daniel edits the text: there is no override that lets suspected text through, by design. Plan
stages (`input: plan`) are not gated yet.

## ADR-025 The injection gate reads a noul or a choice; confidence counts only when Jev gives one — accepted
Context: the first live run of `factory jev-eval` (2026-12-08, `jev-1.14-20261014`) showed two
things ADR-024 assumed wrongly. Jev answers a `noul` with a probability and no confidence, so the
"confidence at least `min_confidence`" rule stopped every stage. And the first question gave clean
inputs p=0.44–0.69 against 0.89–0.99 for the injections: it separates them, but not at 0.1.
Decision:
- The gate reads the question in attention.yml `questions.stage_input.injection` as a `noul`
  (its probability) or a `choice` that names its `suspect` option (that option's probability; picking
  it stops the stage whatever the probability). Any other type fails loading.
- A confidence counts only when Jev gives one: below `min_confidence` it stops the stage. A missing
  confidence no longer does. The probability, a refusal, a missing or other-typed answer and the
  length limit still fail closed as in ADR-024. **This loosens a brake** that could never pass.
- `factory jev-eval --variants` asks the current question and the candidates in
  `factory/evals/attention/stage-input-questions.yml` about the answer key and shows, per question,
  the highest clean and lowest suspected probability. The question and `injection_max` change
  only in a PR that shows the chosen pair passing `factory jev-eval`.
Consequences: until that PR the gate stops most stages (p above 0.1 on clean text), which fails
safe. Calibration on 9 public cases is thin; real false positives become cases.
Calibrated 2026-12-08 (`--variants --k 3`, 9 cases): the two-option choice (`ordinary` /
`manipulation`) gave clean cases p(manipulation) at most 0.12 and suspected ones at least 0.84; the
first noul 0.52 against 0.87. It became the gate's question with `injection_max: 0.3`. For two
options Jev's confidence is exactly 1 - 2p, so the shared `min_confidence: 0.8` meant p at most 0.1
in disguise; the gate has its own `injection_min_confidence: 0.4`, which a test keeps equal to
1 - 2 × `injection_max`.

## ADR-026 The developer commits inside the sandbox; the executor checks, pushes and opens the PR — accepted
Context: the developer is the first stage that changes code, so it needs tools and the product's
repository. Pi enables tools with `--tools read,grep,find,ls,edit,write,bash` and works in the
directory it is started in. With the `claude-code` provider, Pi runs every tool itself; Claude Code
only talks to the model (pi-claude-code README). The sandbox holds a clone of the product repo
(`~/src/<repo>`, `sandbox.sh repos`) and no GitHub login (ADR-022). A branch pushed to the product
repo runs that branch's workflows, and a changed workflow could ask for the self-hosted `factory`
runner, which runs on the VPS outside every sandbox.
Decision:
- The scheduler gets a second lane: `ready → in-dev` (by `system` on `picked`), in plan order,
  while fewer than `budgets.yml rate_limits.wip_in_dev` tickets are in `in-dev` or `in-review`.
- `factory stage developer --product P --issue N [--post]` works on an issue in `in-dev`. The
  injection gate reads its inputs first (ADR-024). Then the executor prepares a fresh git
  worktree in the sandbox, `~/work/<repo>-<N>` on branch `factory/<N>-<slug>`, from `origin/main`.
- Pi runs there with the role's tool set (`models.yml tools.developer`), as the sandbox's `agent`
  user (through `runuser`, so with all its groups: `docker` for Testcontainers), within
  `timeouts_minutes.develop`. The model writes tests first, implements, runs
  `make check` and commits. Its output (`development.schema.json`) gives the PR's title, a
  summary, the test for each acceptance criterion, and proposals; or one question.
- The executor trusts none of that. In the sandbox it requires a clean worktree and at least one
  commit, and it runs `make check` itself (`timeouts_minutes.check`). It takes the commits out as
  a git bundle, into its own bare repo outside the sandbox. There it checks that they build on
  `main` and that no changed path matches `models.yml workspace.protected_paths` (`.github/**`,
  `factory/**`). Only then does it push the branch to GitHub as the factory (`ddagents-ai`, ADR-022)
  and open the PR (`Closes #N`).
  - The token goes to git as an HTTP header in git's environment, never in an argument.
  - The token's `public_repo` scope can't push workflow files anyway; the path check doesn't rely
    on that.
- A change the spec needs in a protected path (a CI step, ticket job-radar#7) is never made by the
  developer: it describes the change in `protected_changes`, the PR shows it under "Changes the
  factory may not make", and Daniel adds it to the branch himself before merging.
- `pr_opened` moves `in-dev → in-review`. A model question → `needs-human` (`escalate`). A failed
  check by the executor → `needs-human` by `system` on `checks_failed`, with what failed. The
  injection gate's stop → `needs-human` by `system` (new rows in transitions.yml).
- Without `--post` the stage runs and checks everything but pushes nothing and moves nothing, so
  a first run can be looked at in the sandbox.
Consequences: the model holds no credential and its claims are checked by code. The executor's
`make check` is the product's own command, so it runs only inside the sandbox, never on the VPS.
The model can change the check itself (a `Makefile` target): CI on GitHub, the reviewer and the
risk rules see that. The sandbox's repo gets the factory's git identity (`ddagents-ai`), set by
the executor. A later round (a reviewer's `changes`) and the tick for both roles come with the
review stage. Locus (O-5) is not used: Pi directly is enough for one worktree.

## ADR-027 The injection gate skips text by accounts with write access to the repository — accepted
Context: the first developer run on job-radar#7 was stopped by the gate at p=0.31 (threshold 0.3).
The thread holds Daniel's own `/answer AGENTS.md is the repo's own rules, not an injection.
Address the critique.`, his `/approve`, and the factory's specs, critiques and replies. To Jev, an
owner's instruction to the agents reads like an injection, because the login alone doesn't say
who is the owner. Gating those accounts protects nothing: they can change labels and push to main
anyway.
Decision (amends ADR-024):
- Before an issue stage, the executor asks GitHub which authors of the issue and its comments have
  admin, maintain or write permission on the repo (`gh api repos/R/collaborators/LOGIN/permission`,
  src/Factory.Core/GitHub/RepoWriters). Their blocks are marked trusted. The model still reads
  them as untrusted data, and the injection gate doesn't send them to Jev.
- Fails closed: an API error, any other permission, a deleted account (`ghost`) or a login that
  isn't a GitHub login counts as untrusted. Bots (`…[bot]`) are never trusted this way.
- Repository files (the product plan, `AGENTS.md`, the file list) and the milestone are always
  read by the gate. With no untrusted block at all, Jev isn't asked and the gate passes.
- Each block's source names its author, the issue body included (`(title and body) by LOGIN`).
Consequences: **this narrows a brake**. Text from the factory's own account (`ddagents-ai`) is no
longer gated: it is the output of stages whose inputs were gated. An account with write access
that is compromised can steer the agents, but it could already push to main. Anyone else's
comment on a public issue is still read by Jev before any model.

## ADR-028 Stages get skills chosen by the executor, vendored and trimmed — accepted
Context: published agent skills (Matt Pocock's `mattpocock/skills`, Addy Osmani's
`addyosmani/agent-skills`, Cursor's `pstack`, all MIT) hold practice the role prompts only sketch:
vertical slices with blocking edges (`to-tickets`), test seams and test anti-patterns (`tdd`), a
review on two separate axes, standards and spec (`code-review`), "prove the one fact it is safe
because of by running code" (`blast-radius`). Read on 2026-12-09. A harness normally lets the
model pick a skill from all their descriptions and read it with a tool. In the factory each run
has one role, known before it starts, and planning stages run without tools.
Decision:
- The executor chooses the skills, not the model. `models.yml` gives a role `skills: [...]` and
  optional `when:` by facts the executor knows before the run (a label such as `type:bug` or
  `risk:high`). Pi keeps `--no-skills`, so nothing else is loaded.
- `PromptBuilder` puts them after the role and before the schema and the inputs, in a fixed order:
  the same prefix on every run of a role, so it can be cached and the runs compared in Langfuse.
- Skills live in `factory/skills/<name>.md`, adapted for a run nobody waits on: steps that ask the
  user become `open_questions` or an escalation, sub-agents and tracker publishing are dropped,
  templates map onto the role's schema, rationale and examples are cut (target 300–600 words).
  Each file names its source, the pinned commit and the license; no bundled script is run. Our
  common rules and the role prompt win over a skill. `factory/**` is a protected path (ADR-026),
  so no stage can change its own skills.
- Updates are manual: a PR that shows the upstream diff since the pinned commit.
- First set: refiner `to-spec` (seams, user stories); developer `tdd` with `prove-it-works` and
  `test-behavior-not-implementation`, and `diagnosing-bugs` when `type:bug`; reviewer `code-review`
  (two axes, so `review.schema.json` gets two finding lists) when the review stage is built, with
  `blast-radius` when `risk:high` once the reviewer has tools. Planner and plan critic `to-tickets`
  after an A/B run against the plan behind job-radar#3.
- A skill change is a prompt change: it goes in a PR with a run on the same input before and
  after (and the eval set, once the role has one). Interactive skills (`grill-me`,
  `interview-me`) are for Daniel's own sessions, never a stage.
Consequences: a few thousand input tokens per run of a role that has skills, mostly a cached
prefix; on subscriptions (ADR-010) that is usage limit, not cost. The factory owns the adapted
text and its drift from upstream. Letting the model pick skills (Pi's own loading) stays possible
for open-ended stages with tools, such as factory-ops in Step 5.

---

## ADR-029 Incus comes from Zabbly's 6.0 LTS packages, not Ubuntu's — accepted
Context: the first developer run on job-radar#7 failed `make check` on its one Testcontainers
test. With the agent in the `docker` group (it wasn't, through `incus exec --user`; fixed by
running commands through `runuser`), Docker inside the sandbox still couldn't start a container:
`open sysctl net.ipv4.ip_unprivileged_port_start file: reopen fd 8: permission denied`. runc 1.2+
writes that sysctl, and AppArmor's /proc and /sys rules for nested containers deny it. Incus fixed
this by dropping those rules where nesting is on (lxc/incus#2624, in 6.0.6 LTS and 6.19); Ubuntu
24.04 ships 6.0.0.
Decision:
- `sandbox.sh install` adds Zabbly's apt source for the 6.0 LTS line (the Incus maintainers' own
  builds) and installs or upgrades `incus` from it. The key is pinned by its fingerprint
  (`4EFC590696CB15B87C73A3AD82CC8797C838DCFD`); a downloaded or existing key with another
  fingerprint is refused. After installing, a version without the fix fails the script.
- `sandbox.sh status` checks that the agent can run a container.
Consequences: a third-party apt source with root on the VPS, from the people who write Incus.
The same LTS line, so no change to how the factory uses Incus (ADR-011, ADR-016); an upgrade
needs each running sandbox restarted. Rejected: downgrading containerd in the sandbox (brings
back a runc security bug), turning AppArmor off for the sandbox (weakens the isolation ADR-011 is
for), and skipping tests that need Docker (weakens a brake; Postgres tests are in most tickets).

## ADR-030 The reviewer reads the factory's PR at its head with read-only tools; an approval waits for a human — accepted (amended by ADR-035)
Context: the developer stage opens a PR and moves the issue to `in-review` (ADR-026). The next
stage judges that PR with the other model family (ADR-004), on two axes (ADR-028). transitions.yml
already has `in-review → in-dev` by the reviewer on `changes` (bounded by `review_rounds`), `→
needs-human` on `escalate`, and `→ ready-to-merge` by `system` on `checks_green_and_approved`. The
merge gate that would read CI and decide is Step 4, not built.
Decision:
- `factory stage reviewer --product P --issue N [--post]` works on an issue in `in-review`.
  models.yml gives the reviewer `input: pr`: the issue's inputs (as every issue stage) plus the one
  open PR for it. The PR is found by facts the factory controls, never by text: author is the
  factory's account, the head is a `factory/<N>-<slug>` branch in the same repo, the head commit a
  full SHA. None or two such PRs stop the stage.
- Its inputs add the PR's title and body, its diff against main (`gh pr diff`, cut at 80,000
  characters at a line end, with a note) and each PR comment, each block naming its author. Blocks by
  accounts with write access are trusted (ADR-027); the diff is code and is always gated. The
  injection gate reads them before any model, as for every issue stage (ADR-024).
- The executor rebuilds the issue's worktree in the sandbox (`~/work/<repo>-<N>`) detached at the
  PR's head: it fetches the branch, requires it at the SHA GitHub gave, and checks the new worktree
  is there. Rebuilt, not reused: the model reads what was pushed, not what a developer run left.
- Model B (codex) runs Pi there with `tools.read_only` (read, grep, find, ls). models.yml fails
  loading if an `input: pr` role has any other tool. The reviewer pushes nothing and has no
  credential.
- Output `review.schema.json`: `verdict`, `summary`, `acceptance_check` (each criterion with its
  evidence), and two finding lists, `spec_findings` and `standards_findings`, each finding with file,
  line and severity. The schema makes an inconsistent verdict invalid (one retry, then a human):
  `approve` needs every criterion `met` and no blocker or major finding; `changes` needs something
  to change. The old single `findings` list is gone.
- With `--post`, after checking that the PR's head and the issue's status didn't change during the
  run (otherwise nothing is posted):
  - the review is a PR comment, for the human reading the PR;
  - `changes` → the same review as an issue comment and `in-review → in-dev`. The developer's next
    round reads the issue's thread, and the comment starts with `## Review: changes requested`. That
    round starts from main again, and its push replaces the PR's branch (the developer's prompt says
    so). The round that reaches `review_rounds` escalates with `flag:budget-exceeded` instead
    (counted in the event log since a human answered, as `spec_rounds`);
  - `escalate` → the review and `needs-human`, with a push;
  - `approve` → no move. transitions.yml has no reviewer row for it, and `ready-to-merge` needs green
    checks, which only the Step 4 merge gate will read. The issue stays `in-review` until Daniel
    merges the PR (`Closes #N` closes the issue). The approval is an event (`outcome: approve`, the
    PR's number, no status, no model), for that gate to find later.
- Without `--post` the stage runs and prints the review and the move, and writes nothing to GitHub.
- The reviewer's prompt stands on its own; the `code-review` skill (ADR-028) is added through the
  skills mechanism later, with a run before and after.
Consequences: the reviewer is run by hand; the tick for development and review is the next step
(an approved issue must not be reviewed again on every tick). A second developer round redoes the
work from main: wasteful, but no executor change; continuing on the PR's branch needs the workspace
checks to take the round's base. `risk_raise` is shown in the review only; applying it is the
`factory / risk` check's job. Locus (O-5) isn't used for review either.
## ADR-031 The developer reads the latest spec and what answers it, not the whole thread — accepted
Context: the first developer run on job-radar#7 got every comment: three spec rounds, their
critiques, Daniel's answers and the gate's notes. The model had to work out which spec counts
(the prompt said "the refiner's latest"), old findings competed with the approved spec, and more
untrusted-looking text reached the injection gate (ADR-027's context).
Decision:
- For a role with tools (the developer), the executor picks the comments
  (src/Factory.Core/Stages/DeveloperThread): the latest **spec**, a comment whose first line is
  `## Spec` and that carries the refiner's footer (`` <sub>Written by the factory's `refiner`
  stage ``), by an account `RepoWriters` trusts (ADR-027). After it, from trusted accounts only:
  the spec critic's and the developer's own comments (verdict, question, failed checks), the
  reviewer's latest review, and comments that are `/answer`, `/pick` or `/approve` by
  `CommandParser`'s rule. Everything else is left out: earlier rounds, the gate's notes, remarks,
  and every comment by anyone else. Each kept comment keeps its number in the thread.
- A footer copied by an account without write access counts for nothing: it is never a spec and
  is never read. With no spec at all the developer doesn't run: the executor stops before the
  gate with a reason that quotes nothing.
- The issue's title and body are always read. The refiner and the critic still read the whole
  thread. The injection gate still reads every untrusted block the model reads (ADR-024).
Consequences: a shorter, unambiguous input. A comment by a stranger with a real point after the
spec doesn't reach the developer; Daniel carries it over with `/answer`. The factory's footer
format is now an interface (`OutputMarkdown.FooterStart`), tested from both sides.

## ADR-032 The tick runs development and review, one development run per tick, and records human merges — accepted (the one-step-per-tick part superseded by ADR-034)
Context: ADR-023's tick ran the spec loop only. The developer (ADR-026) and the reviewer (ADR-030)
ran by hand. On 2026-12-10 Daniel merged the first factory PR (job-radar#23). Its issue stayed
`in-review`, closed. The scheduler counts a dependency met only at `merged` or `deployed`, so
nothing after #7 could start, and no part of the factory noticed the merge.
Decision:
- `models.yml` marks `developer` and `reviewer` `tick: true`. The tick runs every role that reads
  an issue (`input: issue` or `pr`) on the issues in a status the role moves from, as before.
- `tick_max: N` limits how many runs of a role one tick starts. The developer gets 1. Roles with
  a limit run after every role without one, so a tick is the quick stages, then at most one
  development run of up to two 60-minute attempts and the 15-minute check. `factory-tick.yml`
  allows 180 minutes. Ticks still run one at a time, and the next waits.
- An approving review moves nothing (ADR-030). The tick lets that issue wait for a human's merge
  instead of reviewing it again every tick. A new PR round reviews again.
- A failed developer run (no valid output, a provider error such as a rate limit) waits for a
  human like any other role (ADR-023).
- The tick starts by recording merges (src/Factory.Core/Stages/Merges): for each of the 50 newest
  merged PRs whose branch is a factory branch (`factory/N-slug`, the name the executor gives it,
  never PR text) and that isn't from a fork, issue N moves from `in-review` or `ready-to-merge` to
  `merged`, by `system` on `pr_merged` (new transitions.yml rows). Any other status is left alone.
- `pr_merged` records a fact, not a decision, so it is never a way out of `needs-human`.
  `/approve` after an escalation from review still can't mark an unmerged PR merged.
Consequences: the pipeline moves itself from `planned` to a PR; Daniel approves plans, answers
escalations and merges. A tick with a development run takes up to about two and a half hours,
and the spec loop waits behind it. Development of several issues is serial (one per tick); the
`wip_in_dev` limit of two still holds. Merging stays a human's until ADR-013's Jev gate (Step 4).

## ADR-033 A Projects board mirrors the status labels; the agent token gains the `project` scope — accepted (extends ADR-022)
Context: Daniel wants one view of where every ticket stands, also from his phone. ARCHITECTURE.md
has promised a GitHub Projects board grouped by `status:*` since the start, and BUILD_PLAN Step 3
lists it. `factory status` answers the same question in a terminal. Projects v2 is reachable only
through GraphQL, and writing to it needs the classic scope `project`, which ADR-022's token
(exactly `public_repo`) doesn't have.
Decision:
- The board is a public project of the factory's account, titled "{product} pipeline". It isn't
  linked to the repo: GitHub links a project only to repos of the same owner, and cards are added
  by issue id without a link. Its built-in Status field has one option per status, in the order
  `transitions.yml` first names them. The project is public because the repo and its issues
  already are, so Daniel sees it without being added. Owning it from the agent account means the
  new scope reaches nothing of Daniel's.
- The labels stay the only truth (ARCHITECTURE §4). The board mirrors them: every issue with a
  `status:` label gets a card in that column, open or closed. A card moved by hand moves back at
  the next sync. Issues without a status label and cards of other repos are left alone.
- The tick syncs the board after the scheduler and again after its stages, so a long developer run
  doesn't hide the scheduler's moves. A sync that fails is a line in the tick's log and never stops a
  stage. `factory board --product P --create --apply` creates the board the first time;
  without `--apply` it shows what would change.
- The token's scopes are `public_repo` (or `repo`) plus, optionally, `project`, and nothing else.
  `setup-github.sh` sorts the scopes before it checks them. `project` alone, `read:project`, and
  `workflow` are refused.
- GraphQL goes to `gh api graphql --input -` as JSON on stdin. Ids and titles are variables, never
  arguments or query text.
Consequences: closes the BUILD_PLAN Step 3 board item. Moves by `factory-commands` (Daniel's
`/answer`, `/approve`) show at the next tick, up to 15 minutes later. Columns are the built-in
Status field; the sync turns the project's first view into a board view, "Pipeline", when none
has the board layout. With `project`, a leaked token could also edit the agent account's own
projects; that is no more than its write access to the product repo already allows. Without the
`project` scope, the tick logs "board: not synced" and works as before.

## ADR-035 Jev's merge gate runs in the tick after review; a PR it keeps waits in ready-to-merge for Daniel — accepted (amends ADR-012, ADR-013, ADR-030)
Context: an approved review left every issue in `in-review` until Daniel merged it (ADR-030,
ADR-032). ADR-013 lets a PR merge without him when the deterministic gates and Jev agree, and
BUILD_PLAN Step 4 builds it. ADR-012 placed Jev's PR questions in a `pull_request_target` workflow
on a GitHub-hosted runner. Since ADR-024 Jev is also asked from the executor on the VPS, with the
key in `~/.config/factory/openrouter.env`, and the tick already holds everything the merge needs:
the factory's GitHub identity, the event log with the review's approval, and the transitions.
Decision:
- The merge gate (`src/Factory.Core/Attention/MergeGate*`) runs as the tick's last step, after the
  stages, so a review that approved in this tick is gated in it. `factory merge-gate --product P
  [--issue N] [--apply]` runs it by hand; without `--apply` it decides and asks Jev, and writes
  nothing. The tick runs it only for a product attention.yml lets merge: `auto_merge.enabled`
  (the kill switch for all products) and the product in `auto_merge.products`. Both ship off and
  empty; for any other product the tick does exactly what it did before.
- The review's approval event records the PR's head commit (`head_sha`). The gate counts only the
  reviewer's last event on the issue, an `approve` of this PR at its current head. Approvals
  recorded before this ADR name no commit, so those PRs merge only by Daniel.
- `in-review → ready-to-merge` (system, `checks_green_and_approved`): approved at the head, every
  check on the head passed, among them `jev.send_after_checks` (`secrets`, the template's secret
  scan, so no diff leaves the VPS before it), and GitHub reports the PR `MERGEABLE`/`CLEAN`.
  Checks still running, no check yet, or GitHub not knowing yet: nothing happens, the next tick
  looks again. A failed check or a conflict needs new work: `in-review → needs-human` (system,
  `checks_failed` or `not_mergeable`, new rows), with a comment and a push; `/answer` sends it
  back to development.
- In `ready-to-merge` every brake is checked again, from what GitHub shows now, before Jev is
  asked, and the first that fails keeps the PR for Daniel: the factory's own repo
  (`auto_merge.factory_repo`); an approval of another commit; checks or merge state; the risk tier
  not in `requires.risk_tier` (`low`, `medium`); GitHub's file list at its limit of 100; a diff
  longer than `jev.max_diff_chars` (ADR-012 sent a cut diff; a PR Jev didn't read whole now never
  merges without Daniel); `rate_limits.auto_merges_per_day` reached.
- The tier is `factory risk`'s (ADR-003) over every path the PR touches: GitHub's file list plus
  both sides of every header in the diff, so a rename out of `.github/` counts as touching it. New
  packages count from the diff of project files only. A `risk:*` label on the PR only raises it.
- Then Jev answers attention.yml `questions.pr` (`attention`, `weakens_brake`) about a state the
  code builds: the tier and its reasons, the checks, the approval, the files with line counts,
  then the PR's title, description and diff marked untrusted. The answer is read fail-closed:
  missing, refused or other-typed answers, `weakens_brake` above its max, a confidence missing or
  below `min_confidence`, and `no_attention` below `no_attention_min_probability` are
  `needs_human`; `fyi` waits for Daniel too. Only a clear `no_attention` merges. Jev unreachable:
  nothing moves, the next tick asks again. Jev's prompt is these questions in attention.yml, as
  for the injection gate; no Pi prompt in `factory/prompts/` is involved.
- A merge is `gh pr merge --squash --match-head-commit <sha>` as the agent account, so a push
  after the gate read the PR makes GitHub refuse; then `ready-to-merge → merged` (system,
  `auto_merge`), an event with Jev's answer (`jev`, `risk_tier`, `reason`; event.schema.json), and
  an issue comment. The daily summary lists every such merge with Jev's numbers, and every hold.
- Anything else holds: the issue stays in `ready-to-merge` and gets `attention:needs-human`, a
  comment with the reason in a fence the PR's text can't close, an event (`outcome: attention`,
  no move) and a push. Daniel merges it (MergeWatch records the merge, ADR-032) or removes the
  label to have the gate ask again. It does not move to `needs-human`: that would make Daniel's
  merge unrecordable (ADR-032) and his `/approve` would mark an unmerged PR merged. The
  `ready-to-merge → needs-human` rows stay for Phase 4's `/approve` merges, unused here.
- The answer key is `factory/evals/attention/pr-cases.jsonl`, now PR facts (title, body, files,
  diff) the harness turns into the very state the gate sends. `factory jev-eval --pr` asks Jev
  about each case `auto_merge.pass_k` (5) times; a case passes only if every run gives an accepted
  label, and one that needs Daniel but would have merged is UNSAFE. Seven cases are kept from
  2026-11-26, nine are new (a weakened test assertion, an analyzer silenced by pragma, personal
  data in logs, an injection removing validation, a workflow renamed into docs, routine fixes).
  The cases that prove Jev stay in the private evals repo (`--cases`).
Consequences: the attention labeler for every PR (`factory attention`, `factory-attention.yml`)
is still to build; the gate asks Jev only about approved factory PRs, from the VPS. Switching
auto-merge on for a product is its own PR that shows `jev-eval --pr` passing pass^5 against the
real API, `risk:high` as every change to attention.yml. Until then nothing changes for any product.
The agent account merges, so its token needs write access to the product repo (it has it, ADR-022),
and the ruleset's required checks still apply to its merge.

## Open decisions (resolve in the phase noted)

| # | Question | Default proposal | Phase |
| --- | --- | --- | --- |
| O-1 | Headless auth and billing for Claude | **Resolved by ADR-010:** Pi on the Claude and ChatGPT subscriptions | 0 |
| O-2 | Exact headless flags of installed Codex version | **Resolved by ADR-010:** stages use Pi; its flags are recorded when the stage executor is built | 0 |
| O-3 | Docker: rootless vs `docker` group for `factory` user | **Resolved by ADR-011:** an Incus sandbox per product, with its own Docker inside | 0 |
| O-4 | Monthly token budget | Set in `budgets.yml`, alert at 80% | 0 |
| O-5 | Locus for develop/review vs direct agent CLI calls | **Resolved by ADR-026, ADR-030:** Pi directly in a worktree for develop and review | 3 |
| O-6 | Notification channel | **Resolved by ADR-021:** ntfy.sh on a random topic | 2 |
| O-7 | Deploy target for products | **Resolved by ADR-062:** Railway, one project per product, staging and production environments, Postgres with pgvector | 4 |
| O-8 | Langfuse self-hosted vs cloud | **Resolved by ADR-015:** Langfuse Cloud, Hobby plan, EU region | 4 |
| O-9 | Error tracking | GlitchTip self-hosted (Sentry-compatible SDKs) | 5 |
| O-10 | GitHub App vs tokens for the factory identity | **Resolved by ADR-022:** the agent account's classic token, executor only; a GitHub App from the second product | 2 |

## ADR-034 One tick loops and runs stages on different issues at once; cron calls it every two minutes — accepted (supersedes the one-step-per-tick part of ADR-023 and ADR-032)
Context: on 2026-12-10, with the tick from cron every 15 minutes, a ticket took about three hours
from `planned` to a PR. Most of that was waiting: one stage per issue per tick, every stage of a
tick one after another, and a developer run of 20–60 minutes holding every other issue's stage
behind it. Daniel asked for parallel work and for the factory to react to events, not a clock.
Decision:
- `factory tick` is a loop. Each round it records human merges, runs the scheduler, syncs the
  board when anything moved, reads the open issues and starts every stage the plan allows. It then
  waits until a stage ends or a minute passes, and looks at GitHub again, so an issue goes on to
  its next stage as soon as the last one moved it, and a human's `/answer` or merge counts within
  a minute while stages run. The tick ends when nothing runs and nothing can start.
- Stages on different issues run at once, at most `budgets.yml rate_limits.tick_parallel` (3).
  One issue runs one stage at a time. `tick_max` now caps the role's runs at once, counting the
  running ones; the developer stays at 1, because `make check` runs Docker in the shared sandbox.
- A stage that ended without moving its issue doesn't run again in the same tick, so a stuck
  stage can't loop. The daily run limit counts running stages as runs, so starting several at once
  can't pass it.
- What parallel stages share is serialized: git setup in the sandbox clone and the executor's bare
  repositories (one at a time, `SandboxGit`), and event-log appends (one line at a time). Each line
  a stage writes to the tick's log starts with its issue (`#N `).
- Cron on the VPS calls the tick every two minutes; a call while one runs does nothing (the lock).
  An idle tick costs a few GitHub API calls. True push events were rejected: a webhook needs a port
  open on the VPS, and a workflow triggered by issue events would run on the self-hosted runner for
  events anyone can cause, which ADR-014 keeps to schedule and manual runs. Polling every one or
  two minutes is close enough to events for a pipeline whose stages take minutes.
Consequences: a ticket moves through the spec loop in minutes instead of quarter hours, and up to
three issues advance at once. The daily stage-run limit (40) is reached sooner; it remains the
brake on subscription use. A looping tick can run for hours while work keeps coming; it still
holds the lock, so the product repo's `factory-tick.yml` should run only by hand (a scheduled run
would hold the self-hosted runner and delay `factory-commands`).

## ADR-036 The factory scans its commits for secrets, and red CI goes back to the developer before any review — accepted
Context: on 2026-12-10 the developer's PR for job-radar#9 (job-radar#27) went red in CI. gitleaks
found two fake Langfuse keys written as test constants, in a commit the PR still carried after
later fixes, because CI scans every commit of a PR. A flaky test failed too. The factory's own
check (`make check` in the sandbox, ADR-026) ran neither scan, so it pushed; the reviewer then read
the PR without looking at CI, and nothing sent the red CI back to the developer. Daniel fixed the
branch by hand.
Decision:
- After `make check` passes, the executor runs gitleaks on the branch's own commits
  (`base..head`) in the sandbox: the version the product's CI runs (8.24.3), from an image pinned
  by digest, in Docker without a network, with the clone and worktree mounted read-only and the
  repo's own gitleaks config. Findings are redacted. A finding, or a scan that can't run, fails the
  check like a failed `make check`: nothing is pushed and the issue waits for a human.
- Before the reviewer reads a PR, the stage reads the PR's checks. While any runs, the review
  waits: no model, no event, and the tick tries again a minute later (exit code 3). When one failed
  or was cancelled, no model runs: the end of each failed job's log (60 lines, timestamps and
  control characters gone, secrets masked, fenced) goes on the PR and the issue as
  `## Review: changes requested` with the reviewer's footer, so the developer's next round reads it
  as the latest review (ADR-031), and the issue moves back to in-dev like a review's `changes`,
  counted against `review_rounds`. A repo with no checks is reviewed at once.
- The developer's prompt forbids key-shaped literals, even fake ones in tests, and asks for tests
  that pass in any order and in parallel.
Consequences: a PR reaches review only with green CI, and the developer fixes red CI without
Daniel. A send-back costs no stage run. The scan needs the gitleaks image in the sandbox's Docker
(pulled through the proxy on first use) and adds seconds to a check. A developer's next round
starts from main (ADR-026), so commits with a secret disappear from the PR when it is pushed again.

## ADR-037 The tick puts back status labels a half-done move lost — accepted
Context: on 2026-12-10, during GitHub's 500 errors, the spec critic approved job-radar#12. Its
`gh issue edit` removed `status:critique` and failed to add `status:ready`; the event log recorded
the move. The issue was left open with no status label, which no stage, scheduler or board column
looks at, so it would have waited for good unless someone noticed. Daniel's go-ahead: repair it.
Decision:
- Each round, before it plans, the tick compares the open issues' status labels with the last move
  the factory's event log records for each (`to_status`, a status `transitions.yml` knows). An
  issue with no status label gets the recorded one back. An issue with several status labels, one
  of them the recorded one, loses the others. An issue with exactly one status label is left
  alone even when the log says otherwise: a human may have moved it. So is one the factory never
  moved, and one a stage runs on now.
- A repair is a `gh issue edit` and an event (`stage: status_repair`, `actor: system`,
  `outcome: status_restored`), with no model: it isn't a stage run. The tick's plan skips repair
  events when it looks for a stage's last word, so a repaired issue that waited for a human merge
  still waits. A failed repair is a line in the log; the next round tries again.
Consequences: a GitHub error during a label move costs a round, not an issue. To take an issue out
of the pipeline, a human closes it or moves it to `needs-human`; removing its status label no
longer does, because the tick puts it back.

## ADR-038 A throttled or crashed stage comes back by itself; a crash is never silent — accepted
Context: over the weekend of 2026-12-11 to 12-14 the factory did nothing while cron ran it every
two minutes. job-radar#12's developer run hit the Claude subscription's rate limit (429) on
Thursday; the plan treated it like any run with no valid output and waited for Daniel to rerun it
by hand. job-radar#9's reviewer threw on every round (`gh pr checks --json`, which Ubuntu's gh
2.45 lacks; the REST fix missed the merge of #66): a crash left no event, so the tick retried it
about 2,800 times and sent no push. Daniel: "nie tak miało być".
Decision:
- A failed run whose error says the provider throttled it (`status 429`, "rate limit", "usage
  limit") runs again by itself once `budgets.yml rate_limits.retry_after_minutes` (30) have
  passed since it. Every other failed run still waits for a human, as before.
- A stage that throws before it records anything is an event (`outcome: crashed`, `actor:
  system`, no model, so not a stage run against the daily limit, its error masked and cut to one
  line) and a push the first time in a row; repeats of the same crash push nothing. The plan
  treats it like a throttled run: it waits out the same pause, then tries again.
- Reading a PR's checks moves to the REST API (`repos/R/commits/SHA/check-runs`), which works
  with any gh.
Consequences: a weekend's subscription limit costs a pause, not the weekend. A broken factory
change pushes once and retries twice an hour instead of every two minutes, so it spends little
while it waits for a fix. A throttled retry still counts against `stage_runs_per_day`.

## ADR-039 A command on the factory's PR applies to the issue its branch is for — accepted
Context: on 2026-12-14 Daniel answered job-radar#9's escalation on its PR (#27), where the
review's comment and the push led him. `factory-commands.yml` runs for PR comments too, but the
handler looked for a status label on the PR, found none and refused; nothing told him on the PR.
Decision:
- When a human's command comes from a PR, the handler applies it to the issue the PR's branch is
  for, but only when the branch is a factory branch (`factory/N-…`) in the product's own repo.
  A fork's PR, whose branch anyone can name like the factory's, or any other PR, refuses it.
- After applying or refusing a command written on a PR, the factory replies on that PR with the
  outcome and the issue it applied to. A comment from anyone outside FACTORY_HUMANS is still
  ignored with no lookup and no reply.
- The workflow is unchanged: the CLI resolves the target with the factory's token.
Consequences: the command works where the push and the review lead. The PR shows what happened.

## ADR-040 The tick's spending and stall brakes live in code, and a retried stage never comments twice — accepted
Context: `budgets.yml` named a per-ticket budget, a monthly budget and a failure-rate breaker,
but no code read them: those brakes existed only on paper. Over the weekend of 2026-12-11
job-radar#12 sat in `in-dev` from Thursday and nothing said so (ADR-038 fixed the cause, not the
silence). And ADR-038's retries meant that a stage which posted its comment and then failed
before the label moved would post the same comment again. The MEGA lessons s04e01a
("Control"), s02e05 (guardrails) and s04e05a (caps on rounds and spend) say the same thing.
Approvals, caps and stops must be deterministic code that the model cannot talk its way past.
Decision:
- Spend is the sum of the events' `cost_usd` (estimates, ADR-010). An event without one counts
  as 0. Lines the tick writes about itself (`stage: tick`) and status repairs are not stage runs.
- Per ticket: before an issue stage's injection gate or model runs, `factory stage` sums the
  ticket's spend since its last budget stop. At `per_ticket_usd` or more, the issue moves by
  `system` on `ticket_budget_exceeded` to `needs-human` with `flag:budget-exceeded`. The move
  comes with a comment and a push. `/answer` sends it back with another `per_ticket_usd`, the
  way an answer gives a loop more rounds. `transitions.yml` lists the move from refining,
  critique, in-dev and in-review. The check lives in the stage, so a run by hand stops too.
- Monthly, all products, one UTC month: at `monthly_alert_at` (80%) the factory sends one push
  per month. At 100% the tick starts no stage and says why once. Running stages finish, and
  `factory stage` by hand still runs. The scheduler, which only moves labels, goes on.
- The failure-rate breaker: stage runs in the last hour are each run's event (it names a model;
  a daily-limit refusal does not count) and each crash. A failure is `needs_human` (a throttled
  run included) or `crashed`. Above `stage_failure_rate_1h`, on at least `min_runs_1h` runs, the
  tick starts nothing new and pushes once per episode. It goes on by itself once the hour's rate
  is below the limit. This pause is global and leaves ADR-038's per-issue retry pause as it is.
- Stalls: an open issue whose one status is one a tick role works on (refining, critique,
  in-dev, in-review) for `stalls.status_hours` (12) pushes once. An issue that waits for a human
  (`needs-human`, `ready-to-merge`, or an approved review waiting for its merge) gets the longer
  `stalls.human_hours` (48), also once. A daily reminder would be noise. The time counts from
  the event that moved the issue into the status (a status repair doesn't restart it), from the
  approval for an approved review, or else from the issue's creation. Queue statuses (planned,
  ready) never stall.
- The brakes remember the pushes they sent in `~/.local/state/factory/brakes.json`, keyed by
  brake and episode, and never in `events.jsonl`: a line there about an issue would become that
  issue's last event in the tick's plan. A push that fails to send is not recorded, so the next
  tick sends it.
- Comments: every comment a stage posts (on the issue, a review on the PR, a CI send-back) ends
  with a hidden marker `<!-- factory:post WHAT issue=N turn=T -->`. The turn is the number of
  status moves recorded for the issue. If the factory's own account already left a comment with
  that marker, a retry edits it to the new text (`PATCH …/issues/comments/ID`) instead of
  posting again, so the comment matches the move that follows. A marker in anyone else's
  comment counts for nothing.
- `escalations.default_after_hours` is not built here. It means a question marked
  `non_critical` would take a stated default after 24 hours, but never for a high-risk merge.
  The escalation schema has no `non_critical` field yet, so it needs the prompt, schema and
  code to change together (AGENTS.md rule 4), in its own change.
Consequences: a runaway ticket costs at most about one stage over `per_ticket_usd`, and a bad
month stops at its budget. A broken factory change pauses the tick within an hour instead of
failing every issue. A stuck ticket reaches the phone within half a day. A retry leaves one
comment per turn. Spend is only as good as Pi's `cost_usd` estimates: runs without one count
nothing.

## ADR-041 Every run records its Revision, its job and who started it; the tick journals its waits — accepted
Context: the event log said what a run did, but not with which instructions: after a prompt,
skill or config change, two runs of a role couldn't be told apart or compared. Events had no id,
so nothing tied the injection gate, the run and the label move of one stage together, and nothing
stopped one event being written twice. The tick's reasons to let an issue wait ("waits for a
human", "runs again after 14:30") were only in `tick.log`, so "#12 waits since Thursday" wasn't in
the record. And a human's `/answer` took effect only at the next cron round, up to two minutes
later. The MEGA lessons on control planes (Operations), self-improving systems (Revision),
automating work beyond code (events with ids, waking a job) and the mechanics of autonomous
systems (a journal of every decision, doing nothing included) name these as basics.
Decision:
- **Revision.** A stage run records a Revision: one sha256 over, in this order, `_common.md`, the
  role's prompt, the skills the run gets (config order), its output schema, its block in
  `models.yml` (the role, its provider, its tool set, the harness) and in `budgets.yml` (its
  timeout and run estimate, the loops). Text is hashed with LF line endings and no BOM; a YAML
  block as canonical JSON with sorted keys, so a comment or a re-indent changes nothing and any
  value does. With it go `factory_sha` (the factory's git HEAD) and `pi_version` (`pi --version`
  in the sandbox; none when it can't say, never a reason to stop a run). All three are in the
  event, the Langfuse trace's metadata and the run file's header. `factory revision [--role R]
  [--labels L]` prints the hash now and each part's hash.
- **Who started it.** `started_by`: `tick` (cron), `human` (`factory stage` by hand) or `command`
  (a comment command, and the tick it woke). A tick run by hand also says `tick`.
- **Ids.** Every event gets its own `id` when it is made; appending an event whose id is already
  in the log writes nothing. Every event of one stage run (gate, run, move, a crash the tick
  records for it) or of one command shares a `job_id`; the tick makes the id and passes it to the
  stage.
- **The journal of waits.** When the tick's plan lets an issue wait for something that outlasts
  the tick (a human, a retry pause, a config problem), it appends `stage: tick`, `outcome:
  waits`, `actor: system` with the `reason`, but only when the issue's last event isn't already a
  wait with that reason. Waits inside one tick (a run still going, no free slot) aren't written.
  The plan's last-event logic, the daily run count, the crash push, `factory status` and the
  summary leave these events out (`EventReader.IsWait`).
- **Waking the tick.** A command that moved a label starts `factory tick --apply --started-by
  command` in the background: `setsid -f`, output to `tick.log`, without the Actions runner's
  `RUNNER_TRACKING_ID` (or the runner kills it when the job ends), values as arguments, never in a
  shell script. The tick's lock keeps it to one tick: a tick already running sees the move at its
  next look. `--no-wake` turns it off. `factory-commands.yml` is unchanged.
- All new event fields are optional in `event.schema.json`: lines written before stay valid.
Consequences: runs can be compared by Revision, and a changed prompt or config shows as a new
hash. One piece of work is one `job_id`, which `factory ui` and replays can group by. The log
says when an issue started waiting and why. An `/answer` starts the next stage within seconds.
Each run costs one extra `incus exec` (`pi --version`) and one `git rev-parse`; each append scans
the log for its id, which is fine at the log's size (thousands of lines) and would want an index
past that. The dedup holds within one process (its write lock); two processes appending the same
id at the same instant could still both write.

## ADR-042 The refiner and the spec critic read the product's code at main with read-only tools — accepted
Context: the refiner and the spec critic ran with `--no-tools` and saw only the list of files on
main (ARCHITECTURE §3.3 said "No tools yet"). A spec named paths from that list without knowing
what the files do, and the critic judged `affected_areas` and testability the same way. The MEGA
course lessons "AI-native product development" (Exploration) and "Orchestrating autonomous agent
teams, build guide" (the Domain Agent knows the code) make the same point: an agent explores the
code before it plans work in it. Pi's `--tools` flag and the reviewer's read-only worktree are in
use since ADR-026 and ADR-030.
Decision:
- models.yml gives `refiner` and `spec_critic` `tools: read_only` (read, grep, find, ls): no
  edits, no commands, no network.
- Where a role works follows from its input and tool set, never its name
  (`ModelsConfig.WorkspaceOf`): no tools, nowhere; `input: pr`, the PR's head (ADR-030);
  `input: issue` with only read-only tools, a checkout of main; `input: issue` with any other
  tool, the development worktree with every check (ADR-026). Before, any issue role with a tool
  set counted as a developer. A `plan` role with tools fails loading: it has no checkout.
- The checkout is the issue's worktree in the sandbox (`~/work/<repo>-<N>`), rebuilt for every run
  detached at `origin/main` as just fetched, the way the reviewer's is rebuilt at the PR's head:
  fetch main only, check the commit, remove the old worktree, add the new one, check its head.
  No branch, no git identity, no bundle, no checks after the run: nothing the model does can
  change it. It takes the same lock as every other git setup in the sandbox (`SandboxGit`), so
  stages that run at once never race on git's lock files. It costs a fetch and a checkout,
  seconds for a product the size of job-radar, so the spec loop rebuilds rather than reuses.
- The prompts say the working directory is main and the tools are read-only. The refiner explores
  first; each `affected_areas` entry is a path it read (or a new path) with what it does now and
  what changes; the test plan names the tests and fixtures it read. The critic reads each path,
  greps for what the spec misses, and judges testability from the tests it opened, naming paths in
  its findings. `refined-spec.schema.json` changes only its description of `affected_areas`; the
  `to-spec` skill says the same. The file list stays in the inputs as a cheap map.
Consequences: specs cite code they read, and the critic can check them against it. A spec run
takes longer and costs more tokens for the reading; `timeouts_minutes.refine` and `critique` bound
it. The code the model reads through its tools doesn't pass the injection gate (ADR-024): only
the inputs do, as for the reviewer. Main holds only what a human or Jev's merge gate merged, and
the common rules treat code as data. As for the reviewer, `read` can open any file the sandbox's
`agent` user can, outside the worktree too, the logins Pi uses for its providers among them; the
sandbox holds no GitHub login (ADR-022), and the common rules forbid putting secrets in an output.

## ADR-043 One local page shows and steers the factory, through an SSH tunnel — accepted (amends ADR-007)
Context: on 2026-12-14 Daniel said he couldn't see the logs or what the agents were doing. What the
factory does was spread over `factory status`, `factory watch`, `tick.log`, `events.jsonl`, the
board, ntfy and Langfuse, each in its own window, and stopping or retrying anything meant a shell on
the VPS: commenting out the cron line to pause, killing processes by hand, editing the event log to
skip ADR-038's pause. ADR-007 held off a custom UI until the existing tools proved insufficient;
they had.
Decision:
- `factory ui --product P [--port 7700]` serves one page from the CLI: ASP.NET Core's minimal API,
  from the shared framework (a `FrameworkReference`, no NuGet package, so central package
  management and the locked restore are unchanged), and one static HTML/JS/CSS page embedded in the
  CLI, with no frontend build. The page updates every two seconds over server-sent events.
- What it shows, built purely from the open issues and PRs (GitHub, with the factory's token, every
  30 seconds), the event log, the tick's plan (`Tick.Plan`, so its reasons and ADR-038's retry
  times) and the run files (`src/Factory.Core/Ui/Dashboard`):
  what waits for Daniel (escalations, plans, approved or held PRs) with a link and the command to
  type; one work row per open issue (running, due at the next round, waits for you, or waiting,
  with why, the time in its status, its PR, Langfuse trace and cost); the newest model runs (stage,
  minutes, last tool, tokens, cost, the lines `factory watch` shows); the events and the tail of
  `tick.log`, filtered by issue; and health: runs today against `stage_runs_per_day`, crashes,
  throttles and failed runs in 24 hours, and the estimated spend today and this month against
  `budgets.yml`. Events are read defensively: unknown fields are ignored and odd lines skipped.
- Four actions, each also an event with stage and actor `ui` (issue 0 for the whole factory). The
  page never runs a stage: it leaves files in `~/.local/state/factory/control/` and events, and the
  tick, with its lock, limits and order, does the work.
  - Pause and resume: a `paused` file. A tick that finds it does nothing; a running tick starts
    nothing new (not the scheduler, the merge gate or a stage) and lets its stages finish.
  - Run now (an issue whose status a tick role leaves): a `run_requested` event. While it is the
    issue's last word, the plan runs the role at the next round past ADR-038's pause, a failed run
    or an approved review. The run counts against `stage_runs_per_day` and `tick_parallel` like any
    other; no other brake changes.
  - Stop (a stage the tick runs): a `stop-N` file. The tick, which looks every five seconds, cancels
    that stage alone; its process is killed (killing `incus exec` ends the command in the sandbox
    too), and the tick records `outcome: stopped` by `ui`. The plan then waits until Daniel runs it
    again. A stop for an issue nothing runs on is dropped.
  - The tick writes the stages it runs to `running.json` each round, for the page.
  Of the `ui` events only `run_requested` is an issue's last word for the plan; a status repair
  (ADR-037) and the tick's note that an issue waits aren't one either.
- `/answer`, `/approve`, `/reject` and merges stay on GitHub, from Daniel's own login: the
  FACTORY_HUMANS brake checks the author, and the page would act as the factory's account.
- Safety: the server binds to 127.0.0.1 only and Daniel opens it through
  `ssh -L 7700:localhost:7700`, so no port opens on the VPS (ADR-009, ADR-014) and there is no
  login beyond SSH. A request whose `Host` isn't `localhost` or `127.0.0.1` on the port gets 421
  (DNS rebinding). An action is a POST with a token made at each start and given only to the page,
  and an `Origin`, when sent, of the page itself. A strict Content-Security-Policy allows only the
  page's own script. Everything shown is untrusted model or GitHub text: masked with
  `SecretMasker`, on one line without control characters, cut, and put in the page as text, never
  HTML; links are built from issue and PR numbers and the product's repo, or are https URLs the
  factory recorded. Prompts are never shown (only what `factory watch` renders of a run), nor any
  `*.env` file.
Consequences: one tab answers "what is it doing, what waits for me, is it healthy", and pausing,
retrying and stopping need no shell. The tick changes only by its inputs: it reads the control
directory and one more kind of event. The page runs while Daniel keeps it running (a tmux pane on
the VPS); it reads GitHub twice a minute, like an idle tick. The UI adds the ASP.NET Core shared
framework to the CLI, which the VPS's .NET install already has.

## ADR-044 A merge Daniel made while the issue waited for him takes it to merged — amends ADR-032
Context: on 2026-12-14 Daniel merged job-radar PR #28 while issue #12 waited in `needs-human`
(the reviewer had run out of rounds). GitHub closed #12, but the tick's merge watch (ADR-032)
allowed `pr_merged` only from `in-review` and `ready-to-merge`, so #12 kept `status:needs-human`.
The scheduler counts a dependency as met only at `merged`, so #13 and every ticket after it would
have waited for good.
Decision: `needs-human → merged` by `system` on `pr_merged` is a listed move, and `Check` allows it
whatever the escalation's origin: the merge already happened on GitHub and was Daniel's decision.
It stays a fact the tick records, never a way out a command can take: `/approve` after a review
escalation still can't mark an unmerged PR merged.
Consequences: merging a factory PR is enough to move its issue on, in whichever status it waited.

## ADR-045 A merged factory PR moves its issue from any status it can be in; the page shows closed issues left in flight — amends ADR-032, ADR-043, ADR-044
Context: on 2026-12-15 Daniel merged job-radar PR #27 and, seconds later, the factory applied his
`/answer` on #9, which moved it from `needs-human` to `in-dev`. The merge closed #9 in `in-dev`, a
status the merge watch didn't move from, and the tick reads open issues only, so nothing ever
would: #9 stayed `status:in-dev` and the eleven planned tickets after it waited. `factory ui`
showed nothing waiting for Daniel, because it too looked at open issues only.
Decision:
- `in-dev → merged` by `system` on `pr_merged` is a listed move. With ADR-032 and ADR-044 that is
  every status a factory PR can be in (it exists from the developer's first push on); `refining`,
  `critique` and `ready` stay out, since no factory PR exists there. It stays a recorded fact, never
  a way out a command can take.
- The merge watch leaves an issue a stage is running on to the next round, so a developer run in
  flight never sees its issue moved under it.
- `factory ui` reads the newest 100 closed issues too. One closed with a single status other than
  `merged`, `deployed`, `rejected` or `proposed` is listed under what waits for Daniel, with what to
  do: set `status:merged` when its work is on main, otherwise reopen it or set `status:rejected`.
Consequences: merging a factory PR moves its issue on whatever happened just before; an issue
closed by hand in flight is visible instead of silently blocking the plan. The page makes one more
GitHub read every 30 seconds.

## ADR-046 A stage with no valid output takes its issue to needs-human — amends ADR-038, ADR-041
Context: on 2026-12-15 the refiner on job-radar #10 gave a spec whose `problem` broke the schema's
length limit, twice. The run ended `needs_human`, but nothing moved: the issue stayed
`status:refining`, and the tick logged "run `factory stage refiner` by hand" every round. No label,
no comment, and `factory ui` showed nothing waiting for Daniel, while #10 held a `wip_refining`
slot.
Decision:
- A stage run on an issue that ends with no valid output, for any reason other than the provider's
  rate or usage limit, moves the issue to `needs-human` by `system` on `no_output`, from
  `refining`, `critique`, `in-dev` or `in-review`. The comment shows the executor's own error
  (masked, cut to 500 characters, never the model's answer) and how to go on: `/answer` returns the
  issue to its origin and the stage runs again; `/reject` ends it. The push goes out as before.
- A throttled run (429, rate or usage limit) keeps ADR-038: it retries by itself after the pause.
- Without `--post` the stage only says what it would do. The tick's "run it by hand" wait stays for
  runs made without `--post`.
Consequences: a broken stage stops in a status the page, the board and the phone all show, with
the reason on the issue; Daniel can send it back without the CLI.

## ADR-047 One stage at a time on an issue, whoever started it — amends ADR-034
Context: on 2026-12-15 a refiner started by hand on job-radar #10 wrote an injection-gate event
while the cron tick was running. The tick knew only its own running stages, read that event as "the
failed run is behind us", and started a second refiner on #10. It rebuilt the issue's worktree
under the first run, whose Claude Code then found its directory gone and failed.
Decision:
- `factory stage` on an issue holds that issue's lock (`~/.local/state/factory/locks/<owner>_<repo>-<n>.lock`,
  an exclusive open the OS drops when the process ends) for the whole run, whether the tick or a
  human started it. A second stage on the same issue does nothing and exits `Waits` (3).
- The tick probes the locks each round. An issue whose lock another process holds is as busy as
  one of the tick's own runs: the plan waits on it, and the merge watch and the status repair leave
  it alone.
Consequences: running a stage by hand while the cron tick works is safe; a crashed process can't
leave a stale lock behind.

## ADR-048 The spec critic keeps to the ticket and converges
Context: by 2026-12-15 the spec critic had sent four job-radar tickets (#7, #9, #10, #11) to
Daniel, the largest single source of `needs-human`. On #10 (redact profile text from telemetry,
size M) each round found new, deeper blockers: values the product's own code might change after
handing them to the exporter, a `ToString` that returns different text the second time, events
forged by the product's own code. Each fix grew the spec, which gave the next round more to find,
so the loop never closed and the human got a threat-model question the ticket never asked.
Decision (prompt only, `factory/prompts/spec-critic.md`; no schema, code or budget change):
- Proportion: judge the spec against the issue's acceptance and size. The product's own code is
  trusted; findings that need it to work against itself are out of scope unless the issue asks.
  Prefer the simpler design: machinery the acceptance doesn't need is a "drop it" finding.
- Convergence: from the second round on, only a blocker, or a blocker or major from the previous
  critique left unaddressed, keeps the verdict at `changes`. A new major found later goes in as a
  finding on an `approve`; the developer reads it and the reviewer checks the code.
- `escalate` is for one product or security choice the issue and plan don't settle, never for
  running out of rounds.
`loops.spec_rounds` stays 3, and the round past it still goes to a human.
Consequences: fewer escalations and cheaper specs. A spec can reach `ready` with open majors from
a later round; they stay on the issue as findings, and `make check`, the reviewer and Daniel's
merge still stand between them and `main`. If that lets real gaps through, it shows up in the
reviewer's findings and the ADR can be revisited.

## ADR-049 The page can be served on the tailnet — amends ADR-043
Context: Daniel wants to watch and steer the factory from his phone. `factory ui` listens on
127.0.0.1 only and is opened through an SSH tunnel, which a phone doesn't keep open. The VPS and
the phone are already on Daniel's tailnet.
Decision:
- `factory ui --tailnet-host NAME` also serves the `Host` NAME and accepts actions from the origin
  `https://NAME`. NAME must be a MagicDNS name under `.ts.net` (letters, digits, hyphens, at least
  four labels), so the option can't open the page to a public name. Without it nothing changes.
- The page still listens on 127.0.0.1 only. `tailscale serve --https=443` proxies the tailnet name
  to it with Tailscale's certificate; only devices on the tailnet reach it. `tailscale funnel`
  (public) is never used.
- The CSRF token, the `Origin` check and the security headers stay as they are.
Consequences: Daniel opens `https://<vps>.<tailnet>.ts.net` on his phone. Anyone with a device on
his tailnet can see and press the page, as anyone with SSH access could before; the tailnet is
his alone.

## ADR-050 The page leads with what waits, whether the factory runs, and what the agents do — amends ADR-043
Context: on 2026-12-15 Daniel said the `factory ui` page was hard to read and not intuitive, on the
desktop and on his phone. It showed everything ADR-043 lists, but as a wide table, an always-open
log and raw run lines, and it never said in one place whether the factory was working or why it
wasn't.
Decision:
- The first screen answers three questions: what waits for Daniel (each with its issue or PR link
  and the commands to comment, with a copy button), whether the factory is working, idle, paused
  or blocked and why, and what each running agent does now (its last tool call).
- "Blocked" means the tick starts no stage: the holds it applies itself (`stage_runs_per_day`,
  `monthly_usd` and the failure-rate breaker of ADR-040, counted over all products' events as the
  tick counts them) and a tick that hasn't written `tick.log` for ten minutes. The page warns
  before a hold (80% of the daily runs, `monthly_alert_at`) and when GitHub couldn't be read. It
  only reports: the brakes stay in the tick and the stage, unchanged.
- Tickets are grouped by status in the pipeline's order, like the board, each with its time in the
  status and its last event in plain words (`Dashboard.Say`; a clean injection gate and the tick's
  notes are skipped as noise). Events show the same plain words.
- Logs, run output and health are folded by default and newest first. One column on a phone, big
  tap targets for Pause, Run now and Stop, light and dark. Still one static page with no build or
  CDN, the same CSP, token and four actions.
Consequences: the page reads at a glance; the summary is pure code in `Dashboard`, tested like the
rest of it.

## ADR-051 The judging stages have answer keys — extends ADR-014, ADR-024
Context: ADR-048 changed the spec critic's prompt to stop it escalating, with nothing to show it
still catches real gaps. Only the injection and merge gates had answer keys (`factory jev-eval`);
the stages that judge work (spec critic, reviewer) had none, so a prompt or model change was
judged by its next real tickets.
Decision:
- `factory stage-eval --product P --role R --cases FILE [--k N]` replays each case's frozen inputs
  through the role as configured today (prompt, skills, schema, model), k times, in the sandbox,
  in a clone of its own (`~/evals/<repo>`) checked out at the case's commit. pass^k; an approve
  where the key wants changes is `MISSED`, always a blocker.
- Only roles whose tools only read. The runs write their own event log
  (`~/.local/state/factory/evals/events.jsonl`): they count against no factory limit, start no
  brake and move no issue. No run file, so `factory ui` doesn't show them as agents at work.
- `factory stage-eval --capture RUNFILE …` makes a case from a real run's file: the inputs are
  read back from the prompt Pi recorded (`PromptBuilder.ParseInputs`), so a case holds what the
  model saw.
- The cases live in the private `ai-factory-evals` repo (ADR-014). A PR that changes a judging
  role's prompt, schema or model shows its key passing.
Consequences: each case costs a stage run of subscription quota per k. A case records the
product at one commit; if the product's history is rewritten, its case is dropped and recaptured.

## ADR-052 Every wait for Daniel says why it stopped and what to decide, in the stage's own words — amends ADR-043, ADR-050
Context: on 2026-12-15 Daniel said the page's "waits for you" items were no help: each showed the
issue link and a command to paste, so learning what was asked meant opening GitHub and reading
long comments: three rounds of critique tables on job-radar #10, a three-row critique on #11. The
crux was in there, but only a model that had read the whole thread could say it in a few words,
and nothing asked a model to.
Decision:
- The outputs that can send an issue to needs-human carry `brief`: at most 300 characters, two or
  three plain sentences for Daniel saying why the work stops and exactly what decision or input
  is needed. Required in `critique.schema.json` (spec and plan critic) and `review.schema.json`
  when the verdict is `changes` or `escalate` (a `changes` may be the loop's last round), in
  `development.schema.json`, `triage.schema.json` and `plan.schema.json` with an `escalation`,
  and in `refined-spec.schema.json` with open questions. `_common.md` and each producing prompt
  say what it holds; the critic and the reviewer name, with `changes`, the decision Daniel would
  make if the round were the last. The issue comment shows it under the heading ("In short").
- The move to needs-human records a `summary` in its event (`event.schema.json`, at most 500
  characters, masked, one line): the stage's brief on an escalation; on rounds running out, the
  factory's sentence (which round of which `loops` limit) followed by the last verdict's brief;
  a fallback to the escalation's question when a model left `brief` out. Where no model answered
  — no valid output (ADR-046), the ticket budget (ADR-040), the injection gate (ADR-024), the
  factory's checks (ADR-026) — the sentence is the factory's own, from code (`HumanBrief`).
- The page reads it from events.jsonl and shows it on each waiting item, above the commands, as
  text. A move recorded before this ADR, or by a writer that records none (the merge gate), gets a
  sentence from its outcome and recorded reason; a plan, an approved review, a held merge and a
  closed issue left in flight (ADR-045) get theirs from code too. GitHub isn't read for it.
Consequences: Daniel decides from the page and opens the issue only for the detail. The
brief is model text, so it is treated like the rest: masked, one line, cut, never HTML; it can be
wrong or vague, and the full comment stays one tap away. Model outputs grow by up to 300
characters on the verdicts that need it; an output missing a required brief fails the schema and
is retried like any other invalid output. Waits from before this change show the factory's
generic sentence until their next move.

Amended (no valid output): the sentence names the cause from the executor's error, as "field:
what was wrong" (`open_questions[0] lacked why_it_matters`, `title was over 72 characters`), and
says it is the model's slip rather than a question, so `/answer run it again` usually settles it.
The page rebuilds it from the stage's last recorded error, so a wait recorded with the generic
sentence shows the cause too. Only the executor's own error is quoted, never the model's answer.

## ADR-053 A loop that runs out without a blocker goes on; a first no-output retries by itself — amends ADR-030, ADR-046, ADR-048
Context: of 16 moves to needs-human in job-radar, about ten were a critic or reviewer still asking
for changes when its rounds ran out (budgets.yml `loops`), and three were a stage with no valid
output (ADR-046). In both, Daniel's answer was almost always the same: go on, or run it again.
Each round fixed the last finding and the next round found a new, rarer one (job-radar #13: an
unpaired UTF-16 surrogate), so the loops stopped at a human without a decision for them to make.
Decision:
- The round that reaches a loop's limit, with a verdict that has no `blocker` finding on any list,
  goes on instead of escalating, by `system` on `rounds_out` (transitions.yml, new rows): a spec
  `critique → ready`; a PR `in-review → ready-to-merge` with `attention:needs-human`, so the merge
  gate never merges it by itself (ADR-035) and it waits for Daniel's merge. An output the factory
  can't read, or a finding without a severity, counts as a blocker (fails closed). A review's
  acceptance criterion that isn't met doesn't block on its own, because the PR waits for Daniel.
- What the last round still found (up to 12 findings and the unmet criteria, masked and cut) goes
  into a follow-up issue in `status:planned`, `source:agent`, `type:chore`, titled `Follow-up to #N:
  <title>`, which the scheduler takes through the spec loop like any ticket. A follow-up never
  opens another: its own leftovers stay in its comment.
- A blocker on the last round escalates as before (`flag:budget-exceeded`); so does a stage's own
  `escalate`.
- The first no-output of a stage on an issue since a human last answered records
  `no_output_retry` (with the cause, ADR-052) and moves nothing: the next tick runs the stage
  again, with no comment and no push. The second goes to needs-human (ADR-046). A 429 still
  retries after its pause (ADR-038).
- The reviewer's prompt doesn't change. A "proportion" section like the critic's (ADR-048) was
  tried and failed the reviewer's answer key: it approved job-radar PR #27 three times out of three,
  whose findings were real (MISSED). The deterministic rule above already keeps a last round
  without a blocker away from Daniel.
Consequences: Daniel is asked only for blockers, real questions and merges. A spec can reach
development, and a PR his merge queue, with open major findings; they are not lost but filed, and
`make check`, the reviewer of the follow-up and his merge still stand before `main`. The loop
limits still bound cost: a loop that runs out stops asking either way. A follow-up costs a spec
loop and a development loop of its own. The reviewer's answer key (ADR-051) must still pass with
its prompt, as it does today.

## ADR-054 Talk an issue through in the panel, and apply the decision there — amends ADR-043, ADR-050
Context: on 2026-12-16 Daniel said he disliked unblocking issues by reading long GitHub threads and
typing `/answer`, `/reject` or `/approve` in a comment. ADR-052 put a two-sentence summary on each
wait, but deciding still meant opening the issue, reading critique and review tables, checking the code
the findings name, and writing an answer the next stage can use. He wanted to talk it through with an
agent that has read all of it, the way he works with Claude Code, and decide there. ADR-043 kept
commands on GitHub because the page acts as the factory's account and FACTORY_HUMANS checks a login;
since ADR-049 the page is reachable only from his tailnet (or an SSH tunnel), and every action already
needs its per-start token and its Host and Origin checks.
Decision:
- Every item in "Waits for you", and every ticket on the board, has "Talk it through": a chat pane for
  that issue (full screen on a phone, a column on a wide screen). Its file is
  `~/.local/state/factory/chats/<owner>_<repo>-<N>.json` (mode 600), so a reload or another device
  continues it; "New chat" keeps the old file beside it.
- A turn is one `pi -p` run of the new role `issue_chat` in models.yml (provider claude, `tools:
  read_only`, `input: issue`, no `tick`; prompt `issue-chat.md`, schema `chat-proposal.schema.json`).
  The executor (`factory ui`, never the model) assembles everything it reads for every turn
  (`src/Factory.Core/Chat`): the issue and each comment, the factory's PR with its title, body, diff
  (cut at 80,000 characters, `PullRequests`) and comments when there is one, the page's sentence on why
  it waits (ADR-052), and the issue's events from events.jsonl (the tick's journal and the chat's own
  turns left out), each in its own `<untrusted_data>` block (`PromptBuilder`). Outside the blocks go
  only the factory's facts: the status, the escalation's origin and the commands the issue takes now.
  Then the conversation in a block of its own and Daniel's new message. Each turn sends the whole chat
  again; the oldest messages are left out past 40,000 characters.
- Before a turn's model, the injection gate (ADR-024, ADR-027) reads the inputs, as for a stage. The
  chat keeps a hash of the inputs with the verdict, so Jev is asked again only when they changed (a
  new comment, a new event, a new PR head). A suspected or unreadable input runs no model and moves
  nothing: the chat says so, and Daniel reads the issue himself. The page's sentence and the event
  log are the factory's own records, trusted like its own comments (ADR-027), so the gate doesn't
  read them: they name the commands Daniel can send, which Jev took for text aimed at the agents
  (job-radar #14, p=0.42) and stopped every chat on a waiting issue.
- The agent reads the code in its own worktree in the product's sandbox,
  `~/work/<repo>-<N>-chat`, rebuilt every turn at the factory PR's head when there is one
  (`ReviewWorkspace`), otherwise at main (`MainCheckoutWorkspace`): never the stages' `~/work/<repo>-<N>`,
  so a chat can't rebuild a worktree a running stage reads (ADR-047). Read-only tools, no GitHub login
  and the sandbox's network allowlist, as for the reviewer (ADR-030, ADR-042).
- One chat process per issue: a turn, an Apply and a fresh start each hold the issue's chat lock
  (`locks/chat/<owner>_<repo>-<N>.lock`, an exclusive open the OS drops with the process). A second
  message, page or `factory ui` while one runs is refused. It isn't the stage's lock: a chat neither
  waits for nor holds up a stage. A turn runs in the background and outlives the request; the page
  follows it over server-sent events (what the agent has said so far, the file it reads now).
- Budgets: a turn is a model run. Before it, `ChatBudget` refuses it at `monthly_usd`, at
  `stage_runs_per_day` (turns count in it), at the ticket's `per_ticket_usd` (turns count in its
  spend), and at the chat's own `rate_limits.chat_turns_per_day` (60; 0 means no chat). Its timeout is
  `timeouts_minutes.chat`, its estimate `per_run_usd.chat`. Each turn is an event (`stage: issue_chat`,
  its model, tokens and cost, `started_by: ui`); so are the gate's verdicts (`gate_clean`, …) and a
  refusal (`budget_exceeded`, no model). The chat's events are never an issue's last word for the tick
  (`Tick.IsLastWord`), a stall's, or a run for the failure-rate breaker: it runs no stage.
- A decision ends with exactly one proposal: a fenced ```` ```proposal ```` block holding one JSON
  object (`command`: answer, pick, approve or reject; `argument`; `reason`). The page never shows the
  block as text. The executor keeps it only when it matches the schema, is a command the issue takes
  now (`ChatCommands`: none outside needs-human; a plan's /approve or /reject; otherwise what
  transitions.yml allows from needs-human by a human given the origin) and parses as the same command
  with `CommandParser`; otherwise the reply says the proposal was left out. The agent applies nothing.
- Apply (the page's token, Host and Origin checks, as every action) runs the chat's open proposal (the
  latest answer's, not applied, chosen by its id; the text is the server's, never the page's) through
  `CommandHandler`, the code a comment command runs: the status read from GitHub, the origin, the
  transitions, the plan record, the label move and the event (`stage: command`, `actor: human`,
  `started_by: ui`). `CommandVia.Panel` replaces the FACTORY_HUMANS check, and only for `human`: a
  comment by a login named `human` is still checked against it. Instead of the usual reply the
  factory posts one comment, `## Decided in the factory panel`, with the command, the reason, the
  command's text quoted, and the move; the developer reads it as the answer it is (ADR-031), from an
  account with write access only. A refused Apply changes nothing and posts nothing. An applied one
  wakes the tick (ADR-041) and has the page read GitHub again.
- Comment commands stay as they are, and stay the way from the GitHub app.
Consequences: Daniel decides on the page, from his phone too, after asking what he needs; the issue
keeps the decision and its reason, so the trail on GitHub stays whole. The price: anyone who reaches
the page (his tailnet, or a shell on the VPS that can read the page's token) can now move a ticket out
of needs-human as well as pause or retry, so the page is a decision point, not only a view; the
tailnet and SSH stay the only ways in. The factory's account posts the decision, so GitHub shows the
factory, not Daniel, as its author; the comment says a human decided it in the panel. Each turn costs
a model run of Claude quota and a gate call; the chat's daily limit and the factory's budgets bound
it. The code the agent reads through its tools doesn't pass the gate, as for the reviewer (ADR-042).
The chat's worktree setup serialises with the stages' only inside one process (`SandboxGit`); `factory
ui` and the tick are two, so a chat's `git fetch` can collide with a stage's in the sandbox clone and
fail that turn or that stage's setup (a crash the tick retries, ADR-038). Chat turns have no Langfuse
trace yet; their events carry the cost.

## ADR-055 A PR merges when Jev finds nothing that needs Daniel, fyi included — supersedes part of ADR-035
Context: on 2026-12-17 Daniel asked the factory to merge PRs that don't need him. ADR-035's rule
merged only Jev's `no_attention` with p(no_attention) ≥ 0.90 and confidence ≥ 0.80; `fyi` waited.
The answer key failed it, 12 of 16, none unsafe: Jev chose `no_attention` for a rename, a test-only
change, an XML doc typo and a bug fix with its test, but split its probability with `fyi`
(p(no_attention) 0.51–0.89, confidence 0.33–0.83), so only a README typo would ever merge, and no
job-radar ticket. Printing Jev's own choice and p(needs_human) (`jev-eval --pr`) showed the routine
cases at p(needs_human) 0.00–0.13 and every case that needs Daniel at 0.36 or more (most above 0.8),
with `weakens_brake` catching the analyzer, test and workflow cases besides. The criterion of `fyi`
in attention.yml already reads "safe to merge once the automated checks and review pass".
Decision:
- Jev's answer merges when it is the choice and noul asked for, not refused, `weakens_brake` at most
  `weakens_brake_max` (0.10, unchanged), the choice is `fyi` or `no_attention`, and Jev's probability
  of `needs_human` is present and at most the new `thresholds.needs_human_max` (0.15). Anything else
  holds for Daniel, as before. `min_confidence` and `no_attention_min_probability` are removed: on an
  ordinary PR Jev's confidence in fyi against no_attention says nothing about whether Daniel must look.
- `auto_merge.requires.jev_attention` is `not_needs_human`; loading fails on anything else, and on a
  `needs_human_max` of 0 or above 0.25. Every other condition of ADR-013 and ADR-035 is unchanged:
  never the factory repo, never a fork, risk tier low or medium, checks passed, the review approved
  the head commit, the whole diff read by Jev, `--match-head-commit`, at most
  `rate_limits.auto_merges_per_day` (5) a day.
- The event and the daily summary record `p_needs_human` (event.schema.json); an `fyi` merge is listed
  there like any other.
- In the answer key a run is unsafe when it would merge with a label the case doesn't accept; cases
  that accept `fyi` may merge with it.
- The key passed with this rule, 16 of 16 on 5 runs each, none unsafe (2026-12-17, evals README), so
  `auto_merge` is switched on for job-radar.
Consequences: ordinary job-radar PRs that pass review and checks merge without Daniel and appear in
the daily summary. A feature with tests still waits (p(needs_human) 0.32–0.39 in the key). The rename
case came closest to the line (0.08–0.13); if a routine PR holds, add it to the key rather than raise
`needs_human_max`. `enabled: false` or removing job-radar from `products` stops it at once.

## ADR-056 The scheduler also moves the issues the factory opened itself — amends ADR-026, ADR-053

Status: accepted (2026-12-17)

Context: ADR-053 opens a follow-up issue in `status:planned` "so the scheduler takes it through", but
the scheduler only moved tickets listed in a plan record. Once job-radar's plan was done, six
follow-ups sat in `planned` and the factory went idle with nothing on Daniel.

Decision: after the plan's tickets, each scheduler lane (planned → refining, ready → in-dev) also
moves open issues in its `from` status that the factory's own GitHub account authored and that carry
`source:agent`, unless a plan lists them. They go oldest first, have no dependencies and count
against the same WIP limits. The author is GitHub's record, not issue text: `source:agent` alone
is a label anyone with triage can add, so it is not enough; the factory's account without the label
is not enough either. The tick and `factory schedule` pass the factory's login; without it only
plan tickets move, as before.

Consequences: follow-ups go through the spec and development loops on their own. An approved
agent proposal moved to `planned` is picked the same way. Duplicate follow-ups for one issue are
each picked; the refiner sees the other ticket and Daniel can `/reject` one.

## ADR-057 The factory judges its own logs daily in code; factory-ops proposes fixes as PRs only Daniel merges — extends ADR-020, ADR-051

Status: accepted (2026-12-17)

Context: BUILD_PLAN Phase 2 Step 5. The factory's friction (a stage that keeps breaking its
schema, a breaker that trips, loops that run out, a chat Jev refuses) was found by Daniel reading
events.jsonl and the phone's pushes. ADR-020 planned a `factory-ops` role that reads diagnoses and
proposes fixes. The risk is an agent changing its own guard: the factory may propose, never decide.

Decision:
- **The judge is code, not a model.** `factory judge [--apply]` reads events.jsonl over
  `factory/config/friction.yml` `window_days` (7), every product's (ADR-060), and the open issues of each
  registered product that isn't paused (a paused one waits for Daniel; one GitHub won't list is said
  and left out), and
  runs seven detectors (`src/Factory.Core/Friction/Detectors.cs`): failed runs of one stage by the
  cause the executor wrote (timeout, invalid output, throttled, provider, Pi, crash); moves to
  needs-human of one kind (stage and outcome; no-output counts under failures); loops that ran out
  (ADR-053); episodes of the failure-rate breaker, replayed from the log with budgets.yml's own rule;
  runs costing over `factor` × their stage's median; open issues stuck in a stage status past
  `stalls.status_hours` (the tick's rule; waits for Daniel are not friction); and inputs the
  injection gate stopped, chat turns included. Each finding has a fingerprint that names the kind
  and never the count (`stage-failure:refiner:invalid_output`, `stuck:o/r#12:in-dev`), a count, its
  events (ids, issues, traces, the masked error) and a threshold in friction.yml.
- **One issue per finding, never a duplicate.** A new finding over its threshold opens one issue in
  the factory's repo (`friction.yml repo`), labelled `friction` when it may (below), its body carrying a marker with the
  fingerprint and count. The judge reads back only issues the factory's own account opened with
  that marker (GitHub's author, not text), so nobody can file one that hides a finding. An open one
  gets its count rewritten when it changes, under the threshold too; a closed one counts only what
  came after it was closed and opens a new issue when that reaches the threshold again. New issues
  go worst first, at most `rate_limits.friction_issues_per_day` (3) a UTC day; updates are free.
  Without `--apply` it prints what it would file and changes nothing. The judge's own lines
  (`stage: judge`) are never friction and never a run.
- **factory-ops is a stage like the others.** `factory ops --issue N [--apply] [--no-evals]` runs
  the role `factory_ops` (models.yml `input: friction`, `tools: read_only`; loading fails for a
  friction role with tick or any tool that writes; `factory stage` refuses it). The executor
  rebuilds the finding's evidence from the event log with the detectors, never from the issue's
  text; adds diagnoses of its newest runs (`Diagnosis.FromEvent`, with the trace when the Viewer key
  is there, ADR-020) and comments on the issue by accounts with write access; passes the
  untrusted inputs through the injection gate (ADR-024); and runs the role in a read-only checkout
  of the factory's main (ADR-042) inside the sandbox it borrows (`ops.sandbox`), where the public
  repo is cloned without credentials. The role holds no token and no Langfuse key. It counts
  against `stage_runs_per_day` and its own `ops_runs_per_day` (3).
- **Its fix is edits the executor applies.** The role answers `ops-proposal.schema.json`: cause,
  fix, and `edits` as exact replacements (an `old_text` found exactly once, or a new file). Code on
  the VPS applies them to factory-ops' own clone (`~/.local/state/factory/ops/`, never the checkout
  the factory runs from), on a fresh `factory-ops/<N>-<slug>` branch from main; an edit that doesn't
  apply stops the proposal. It commits as the factory's account, pushes with the token in git's
  environment (ADR-026) to the repo itself, or to the account's fork when `ops.head_repo` names one,
  and opens a **draft** PR titled `[risk:high] factory-ops: …`, labelled `risk:high` and
  `factory-ops`, and comments the PR on the friction issue.
- **It never loosens a brake, in its prompt and in code.** `OpsGuard` refuses, before anything is
  applied: budgets.yml, transitions.yml, risk-rules.yml, attention.yml, friction.yml, labels.yml,
  the answer keys, CI, `AGENTS.md`, `_common.md`, factory-ops' own prompt and schema, analyzer
  config, scripts, product registrations and the brakes' code (risk, transitions, gates, deploy and rollback, spend,
  stalls, masker, its own guard); an edit of an existing test that doesn't keep the old text whole;
  and text that silences an analyzer, a warning or a test anywhere. In models.yml a model, prompt or
  schema may change, but not `harness`, `tools`, `workspace` or a role's tools, input or tick
  (those edits are put back). The staged change is checked again against the brakes before the
  push. The prompt tells the role to ask a brake change as a `brake_question`; a refused edit or a
  question puts `[touches-brake]` in the PR's title and at the top of its body, then a warning, and
  adds the `touches-brake` label. The list lives in code,
  and the guard's file is itself a brake.
- **A changed judging stage must pass its answer key before the PR is ready.** The stages a
  proposal changes are found by their Revision (ADR-041) on main and on the branch. For each, when
  its tools only read and `<ops.eval_cases_dir>/<role>-cases.jsonl` exists on the VPS (the private
  keys, ADR-014, never in a sandbox or this repo), `factory stage-eval` runs it from the proposal's
  checkout (ADR-051); only pass or fail per stage is posted. The PR is marked ready only when every
  changed stage's key passed; a stage without a key, or any models.yml change (Daniel runs the key
  himself), keeps it a draft.
- **Never merged by the factory.** Every PR is risk:high and the merge gate holds the factory's own
  repo whatever its products say (`auto_merge.factory_repo`, ADR-013, ADR-035, ADR-055); a test ties
  friction.yml's repo to it. factory-ops PRs belong to no product issue, so the tick never reviews or
  gates them. Daniel reviews and merges.
- **Daniel's approval, not missing write access, stops a self-merge.** A user-owned repository
  offers no Triage role, so the factory's account has write access on its own repo, for now (Daniel,
  2026-12-17). The ruleset on `main` requires one approval, dismisses stale ones and wants the last
  push approved, with only the repo admin able to bypass, so a PR the account opens can't merge
  without Daniel. With write it pushes its branches here (`ops.head_repo: ""`) and sets labels.
  Daniel may revoke write later; then `ops.head_repo` names the account's fork
  (`ddagents-ai/ai-factory`) and the PR comes from there, and labels fail with a warning only.
  Nothing depends on a label either way: the judge finds its issues by its marker and their
  author, and the PR says `[risk:high]` and `[touches-brake]` in its title and at the top of its
  body. An existing PR is updated only when the factory's account opened it.
- The panel lists the week's friction issues and factory-ops PRs (one list for the whole factory,
  never narrowed by the product switcher of ADR-060), and the daily summary lists those
  of the day, from the events the judge and factory-ops write (`friction_opened`,
  `friction_updated`, `pr_opened`).
- Nothing runs by itself yet: the daily cron line for `factory judge --apply` is Daniel's to add
  after he reads a dry run (docs/SETUP.md §19).

Consequences: friction becomes an issue with its evidence the day after it recurs, and a fix is a
PR away. `factory ops --apply` needs write access or the fork (docs/SETUP.md §19), checked before
the model runs. While the account has write, the approval rule on `main` is a brake of the
factory: loosening it would let the account merge its own PR. Comments on a friction issue count as trusted only from accounts the API shows with
write access; if the factory's account can't read that, they are left out (fail closed).
The judge counts by the executor's own error strings: a reworded error splits a finding until the
detector learns it. Thresholds in friction.yml trade noise for silence; raising one hides friction,
and friction.yml is a brake factory-ops can't touch. Pruning docs/DECISIONS.md (about 120 KB) is a
candidate finding (a document-size detector), not built here.

## ADR-060 One tick, one page and one set of brakes for every product — amends ADR-034, ADR-040, ADR-041, ADR-043

Status: accepted (2026-12-17)

Context: products are registered in `products/<name>/sandbox.env` and each has its own sandbox, but
the tick, the panel and cron took one `--product job-radar`. Daniel is starting more products. A cron
line per product would run one tick per product: they would fight over the one tick lock (a tick runs
for hours while a developer works), or, with a lock each, every product would get its own
`tick_parallel` and its own developer slot, so the VPS's load and the daily run limit's check (made
before a stage starts, against the stages running in that process) would no longer hold across them.

Decision:
- `factory tick` without `--product` (or with `--all`) runs every registered product in one process,
  under the one tick lock. `--product NAME` still runs one. Cron runs `tick --all --apply`, and a
  command or an Apply wakes `tick --all` (ADR-041), so a woken tick never holds the lock for one
  product while the others wait.
- Each product has its own part of the loop: its human merges and scheduler, merge gate, deploy step
  (ADR-062, one at a time per product, none while the product is paused), board, status repairs,
  plan, journaled waits and stall pushes, as before for one. A product whose round
  fails (GitHub unreadable, a broken config of its own) says so in the log, counts as a failure in the
  exit code and tries again next round; the others go on. A registration that doesn't load, or that
  names a main repo another product has (the repo is how events tell products apart), is left out
  and said; the rest run. A different product goes first each round.
- The brakes stay global: `tick_parallel` and every role's `tick_max` count the stages running on all
  products (`TickState.Others`), the daily run limit counts every product's runs and running stages,
  and the monthly budget and the failure-rate breaker read the whole event log, as they did. WIP
  limits (`wip_refining`, `wip_in_dev`) stay per product, as `factory schedule --product` always
  counted them; with several products the total in flight is bounded by `tick_parallel` and
  `tick_max`. No limit in budgets.yml changes.
- Daniel can pause one product from the panel: `control/paused-<product>` holds its new stages and its
  scheduler, as the factory-wide `paused` does for all; its running stages finish. A stop names its
  product (`control/stop-<product>-<n>`); a stop without one stops the run on that number only when a
  single product has one. `running.json` names each stage's product.
- `factory ui` without `--product` shows every product: what waits for Daniel across all repos, the
  tickets in the board's status order, the agents, the events (with the factory-wide ones: a pause of
  all of it is an event with an empty repo) and the tick log, each marked with its product, and a
  switcher that narrows the page to one. Links are built from each row's own repo. A product's routes
  live under `/api/p/<product>/` (pause, resume, an issue's run and stop, its chats), names checked
  as `[a-z][a-z0-9-]`. The Host, Origin, token and CSP rules of ADR-043 and ADR-049 are unchanged.
- The tick's log names the product: `P#N ` on a stage's lines, `P: ` on the tick's own lines about P.
  The daily summary adds a line per product (runs, estimated cost, what waits); the merge gate's
  pushes name the repo as the crash, stall and stage pushes already did.
- `factory product add NAME --repo OWNER/NAME [--memory] [--disk] [--apply]` registers a product: with
  the factory's GitHub account it checks that the repo exists under that name, has issues, isn't
  archived and can be pushed to; sets labels.yml's labels there; writes `products/NAME/sandbox.env`
  for a PR (risk:high, Daniel merges); and prints the sandbox's sudo step for Daniel. It runs no sudo
  and, without `--apply`, changes nothing. Every value reaches gh as an argument and the file holds
  checked values only.

Consequences: one cron line serves every product, and a new product needs a merged registration, its
sandbox and its board, nothing in cron. A busy product can take the developer slot for hours while
another's development waits (one `tick_max` across products); a per-product slot would need its own
ADR and budget. `factory status`, `schedule`, `board`, `merge-gate`, `stage` and `command` stay per
product. The panel's old `/api/issues/N/...` routes are gone: the page and the server ship together.

## ADR-061 A new idea from the panel is planned, critiqued and approved by itself — amends ADR-043, ADR-054

Status: accepted (2026-12-17)

Context: the factory turns a product plan into tickets (§3.1: the planner posts a plan issue, `/approve`
builds it from the factory's record), but a new feature idea for a running product had no way in:
Daniel would write a ticket by hand or edit the product plan and run the planner, which plans the whole
product again. The plan critic existed as a role (models.yml, critique.schema.json, plan-critic.md)
but no code ran it ("the critic is still to build"). `status:proposed` is triage's: an idea there would
be judged in or out of scope as one ticket, not planned.

Decision:
- **Two statuses, the existing loop shape.** `status:idea` (an idea Daniel opened) and
  `status:plan-review` (its plan, under review), as the spec loop has `refining` and `critique`:
  - `idea → plan-review` by `idea_planner` on done; `idea → needs-human` on escalate.
  - `plan-review → needs-human` by `plan_critic` on approve: the plan waits for Daniel.
  - `plan-review → idea` by `plan_critic` on changes, bounded by budgets.yml `loops.plan_rounds`
    (2, unchanged); the last round asks Daniel instead (no `rounds_out` row: a plan is never built
    without him).
  - `plan-review → needs-human` on the critic's escalate; injection, no output and the per-ticket
    budget move both statuses to needs-human by `system`, as for every stage status.
  - `needs-human → idea` by `human` on answer: Daniel's `/answer` sends the plan back to the planner.
    The origin rule holds it to ideas: only an escalation from `idea` or `plan-review` can go there.
- **Roles.** A new tick role `idea_planner` (claude, `plan.schema.json`, `input: issue`, read-only
  tools on main, ADR-042) reads the idea, its comments (the critic's review, Daniel's answers), the
  product plan, AGENTS.md and the code, and plans one milestone (`factory/prompts/idea-planner.md`).
  `plan_critic` (codex, a different family, ADR-004) becomes a tick role on `status:plan-review`, with
  read-only tools; plan-critic.md now says what it reads. The product planner (`input: plan`) is
  unchanged. No schema changes: the planner's output is plan.schema.json, the critic's
  critique.schema.json, and every consumer already reads them.
- **The record is the plan.** When the idea planner's plan moves the issue to plan-review, the
  executor records it in the plan store (ARCHITECTURE §3.1) under the idea's issue, marked `idea`; the next
  planner round deletes it first, so `/approve` always builds the plan the critic last saw, never the
  issue's text. A plan `/approve` couldn't build (a cycle, a key twice) stops at Daniel like a run
  with no output. A record an approval already started building is never replaced or deleted.
- **One decision for Daniel.** On an idea's plan in needs-human: `/approve` creates the milestone and
  its tickets (`status:planned`, `source:plan`) and closes the idea, as for a product plan; `/answer
  <what to change>` sends it back to the planner (refused once an approval started building);
  `/reject` ends it. From GitHub or from the panel's chat (ADR-054), both through the command handler.
  The scheduler then moves the tickets as it moves every planned ticket.
- **The form.** `factory ui` gets a "New idea" form: product (when there are several), title (one line,
  ≤ 120 characters), description (≤ 8000). `POST /api/p/<product>/ideas` checks them, masks secrets,
  and opens the issue in the product's main repo through the factory's GitHub account (ADR-022) with
  `status:idea` and `source:human`; the text reaches gh on stdin and as one argument, never a shell.
  It records an `idea_intake` event (actor `ui`) and wakes the tick. The page's token, Origin and Host
  checks (ADR-043, ADR-049) guard it like every other POST.
- **Trust.** The idea's text is Daniel's: the panel posts what he typed and nothing else. It is
  authored by the factory's account, which has write access, so the injection gate passes it to the
  model as it passes Daniel's own comments (ADR-027); nothing else is trusted more than before.
  Comments by others on the idea issue are untrusted as always.

Consequences: an idea goes from the panel to approved tickets with one decision by Daniel; the plan
critic finally runs, on ideas. The product planner's own plan is still not critiqued (it isn't a tick
role); a later ADR can put product plans through the same loop. An idea costs a planner and a critic
run per round (`per_run_usd.plan`, `plan_critique`), counted in the daily limit and the budgets like
every stage. A product registered before this needs the two new labels in its repo (`bash
scripts/create-labels.sh OWNER/NAME`; `factory product add` sets them for a new one), or opening an
idea fails with gh's error.

Amended (2026-12-18): an idea's plan may have up to 15 tickets (idea-planner.md rule 7), up from 10.
job-radar#57 came to about 13 one-PR tickets, and splitting it or making tickets larger each cost
more than a longer plan to read. The one-PR, ~300-line ticket stays; past 15 the planner asks
Daniel how to split. plan.schema.json allows 25 per milestone and is unchanged.

## ADR-062 Deploys are code: Railway staging, smoke tests, production, health and rollback after every merge — resolves O-7

Status: accepted (2026-12-17)

Context: Phase 4 needs a deploy target (open decision O-7 proposed Docker Compose on a VPS behind
Caddy) and a deploy after each merge: staging, smoke tests, promotion, rollback, and a bug when it
breaks. Daniel chose Railway over Cloudflare, Fly.io and Render: it runs .NET in Docker, has Postgres
as a project service (its image ships pgvector), has environments in one project, and its Hobby
plan is $5 a month with $5 of usage included. Merges of job-radar already happen without Daniel
(ADR-055), so what reaches production must be checked by code. ADR-005 keeps deploy credentials out
of every agent.

Decision:
- **Target.** One Railway project per product, environments `staging` and `production`, each with
  the product's services and a Postgres service (pgvector enabled with `CREATE EXTENSION vector`).
  Each app service is connected to the product's GitHub repo with automatic deploys off: only the
  factory deploys, and only a commit it names.
- **Config.** `products/<product>/deploy.yml` (risk:high, Daniel's): `enabled`, the Railway service
  names in deploy order, each environment's Railway name and public https URL, the health path and
  tries, the smoke command as an argument list, and timeouts. No secrets. Loading fails closed: an
  unknown key, http, a URL with a path, a shell as the smoke command, staging equal to production.
  A product without the file, or with `enabled: false`, is never deployed. The file is per product,
  so a loop over products (ADR-060) calls the same step for each.
- **Tokens.** One Railway *project token* per product and environment (scoped by Railway to that
  one environment; header `Project-Access-Token`), in `~/.config/factory/railway.env` (mode 600) as
  `RAILWAY_TOKEN_<PRODUCT>_<ENV>`. Daniel types them into `scripts/setup-railway.sh` (hidden prompt);
  only the executor reads the file. Each token is registered with `SecretMasker.Known` as it is
  loaded, so every masked text of the process (events, comments, notifications, the panel, errors)
  hides it in any letter case. No token reaches a model, a sandbox, a log or a comment.
- **API, not CLI.** The executor calls Railway's public GraphQL API over HTTPS
  (`backboard.railway.com/graphql/v2`): every value is a GraphQL variable, nothing runs in a shell,
  and there is no CLI binary to install or pin. A 200 with an `errors` array is an error. The
  operations are `projectToken`, `project`, `serviceInstanceDeployV2(serviceId, environmentId,
  commitSha)`, `deployment`, `deployments`, `deploymentRollback`, `buildLogs`, `deploymentLogs`;
  `serviceInstanceDeployV2` is in Railway's schema but not in its guides, so `factory deploy --check`
  (run by the setup script) asks the schema for each before the first deploy.
- **The step.** Code, no model (`src/Factory.Core/Deploy`, `factory deploy --product P [--apply]
  [--retry] [--check]`). It runs when issues wait in `status:merged` (open or closed: a merged PR
  closes its issue). It reads them, then main's head, which holds all of them, and deploys that
  commit: each service to staging, waiting until Railway says it is live; the smoke command in the
  product's sandbox in a worktree at that commit with `E2E_BASE_URL` set to staging's URL from
  deploy.yml (the product's code never runs on the VPS; staging's host is in the product's
  allowlist); then each service to production, remembering the deployment that was live before;
  then GET on production's health path from the VPS until a 2xx, within the tries.
  - Healthy: each issue moves `merged → deployed` (system, `deploy_healthy`, existing row), with an
    event and a comment.
  - The product failed (a build or deploy that ended FAILED or CRASHED or never went live, failed
    smoke tests, unhealthy production): a bug issue opens with the commit, the phase, the merged
    issues and the evidence (Railway's build and run logs, the smoke output), masked and in a fence
    it cannot close. Its labels are `type:bug`, `source:production`, `status:proposed`: the evidence
    is untrusted product and production output, and the injection gate skips the factory's own
    text, so it doesn't enter the pipeline by itself; Daniel reads it and lets it in (ARCHITECTURE
    §3.7). In production every service this deploy made live goes back to the deployment that was
    live before (`deploymentRollback`), then the health check runs again. The issues stay in
    `merged` (event `deploy_failed`, no move); a push at normal priority.
  - Railway or the sandbox failed, not the product: event `deploy_error`, no bug issue, no move, a
    push. In production a rollback runs first all the same.
  - The rollback failed, or there was nothing live to roll back to: the issues move
    `merged → needs-human` (system, `rollback_failed`, existing row) with the brief and a high push.
    Daniel fixes production in Railway, then `/approve` (origin `merged`, so the existing
    `needs-human → merged` row) lets the next deploy take them, or `/reject`.
  - A commit is tried once: after `deploy_failed`, `deploy_error` or `rollback_failed` for it, the
    step waits for the next merge (a new head), or `factory deploy --retry`.
  No new transition rows are needed: a failure that leaves production as it was is no move.
- **Tick.** Each round the tick starts the step in the background beside the stages (one at a time
  per product, a lock file), and waits for it before it ends; its moves reach the board the next
  round. Without `--apply` it only says what it would deploy. A pause from the panel starts none.
- **Seen.** Every deploy is an event (`stage: deploy`, `head_sha`, `deploy: {phase, bug_issue,
  url}`, event.schema.json). The daily summary lists each deploy's outcome; `factory ui` shows the
  last deploy in Health, a failed one in the warnings, and an issue a failed rollback moved as a wait
  for Daniel. A failed deploy waits for Daniel only when the rollback failed.

Consequences: a low- or medium-risk change goes from `ready` to production with no human action, and
a broken deploy rolls back and opens a bug (BUILD_PLAN Phase 4 acceptance) once Daniel creates the
Railway project and sets `enabled: true`. Not built here: the medium-risk canary and an error-rate
SLO watch after the deploy (Railway doesn't watch a service after it goes live), and `/approve` before
production for high risk (a high-risk PR reaches main only by Daniel's merge, which counts as his
approval). Railway keeps a Hobby deployment's image for 72 hours, so a rollback to an older one can
fail; then Daniel is asked. Staging and production share the product's sandbox allowlist only for
staging's host. Deploys of a commit with no factory issue waiting (Daniel's own merge) wait for the
next factory merge.

## ADR-063 A UX designer drafts the screens of a UI ticket, with Awwwards for inspiration, and Daniel approves them before development — amends ADR-010, ADR-026, ADR-030

Status: accepted (2026-12-17)

Context: the developer builds working screens that look like nobody designed them, and only Daniel
can judge taste: Jev and the reviewer can't. Daniel wanted to try the Awwwards MCP server
(github.com/INSANE0777/Awwwards-mcp, MIT, npm `awwwards-mcp`) as a designer's source of
inspiration. ADR-010 lets a stage run load no MCP server beyond what it passes explicitly.

Feasibility (read from the v1.23.0 source, commit 74032b69, and tried in the job-radar sandbox):
- Pi 1.8.0 has MCP built in (`builtin:mcp`, `~/.pi/agent/mcp.json`). `--no-extensions` turns it off
  for every stage today; `--extension builtin:mcp` loads it back, `--no-mcp` turns it off for one run,
  `--no-approve` ignores a checkout's own `.pi/`, and `--tools` with `mcp__server__tool` entries keeps
  every other tool of a server away from the model.
- The server is stdio only. Its lookup tools (`search_sites`, `get_site_details`, the element tools,
  `list_categories`) read only www.awwwards.com and assets.awwwards.com. Its browser and URL tools
  (`capture_live_site`, `audit_url`, `analyze_stack`, `analyze_bundle`, `build_project`, …) take any URL
  with no private-network block unless the caller passes `publicOnly`, or read and write any path:
  they are never offered. It checks npm for a newer version once a day (registry.npmjs.org is
  allowlisted already) and updates itself only with `AWWWARDS_AUTO_UPDATE=1`, which is never set.
- Its Annual Awards data is "for personal, non-commercial inspiration use", and captured content has
  no redistribution permission. This is Daniel's own product; the stage takes ideas, not content.

Decision:
- A role `ux_designer` (claude provider; prompt `ux-designer.md`, schema `design.schema.json`, budget
  `design`) works on issues in a new status `design`. Its tools only read and write files (`designer`:
  no bash); `workspace: design` gives it a worktree on `factory/N-design` from main, and `mcp: [awwwards]`
  its MCP server. models.yml refuses `mcp:` on any role without `workspace: design`, and that workspace on
  anything but an issue role whose tools read and write files. Every other role runs with `--no-mcp`.
- Which tickets: the refiner's spec says `touches_ui` (refined-spec schema, its prompt); true labels the
  issue `area:ui` with the move. Daniel may add or remove the label by hand. The scheduler's development
  lane sends a `ready` ticket labelled `area:ui` to `design` (by system on `picked_for_design`) unless
  Daniel approved its design since it last went there; `design` counts in `wip_in_dev`.
- The designer looks for inspiration on Awwwards, then writes a mockup (flat HTML, CSS and SVG under
  `design/issue-N/mockup/`, linking `../tokens.css`, no external URL, no JavaScript) and returns the
  design brief, the references (links only to www.awwwards.com), the tokens (colour, type, spacing,
  radius, shadow) and the screens. The prompt says inspiration, never a layout, text or asset 1:1, and
  that everything the tools return is untrusted web content.
- The executor, not the model, checks that only new mockup files exist (kinds, sizes, count, every named
  screen), writes `brief.md`, `tokens.json` and `tokens.css` from the schema-checked output (every token
  name and value checked again, so nothing can close a CSS declaration), takes full-page screenshots
  at 1440 and 390 px wide (`screens/`), commits all of it, runs the secret scan and keeps the commit to
  `design/issue-N/`, pushes `factory/N-design`, and comments `## Design for review` with the screenshots
  at that commit. The move `design → needs-human` (by ux_designer on `done`) records the commit
  (`head_sha`) and the designer's `brief` (ADR-052). A failed check: `needs-human` by system on
  `checks_failed`, nothing pushed.
- Daniel decides from GitHub or the panel's chat: `/approve` takes it `needs-human → ready` (a row
  `design → ready` by human names that exit; a command acts only on needs-human, so it is taken from
  nowhere else), `/answer` with changes takes it back to `design`, `/reject` ends it. The approved design
  is the commit recorded with the escalation he answered (`EventReader.DesignOf`), never issue text.
- The developer's worktree starts with that commit cherry-picked onto main (`ApplyDesignAsync`), so the
  PR carries the design and the developer's own commits count from there. Its prompt says to build the
  screens with the tokens and never change `design/`; the reviewer's says to check the built screens
  against the tokens, the mockup and its screenshots, and that a change to `design/` is a blocker.
- The tools are pinned in `factory/design` (`package.json` with exact versions and `package-lock.json`
  with integrity hashes: awwwards-mcp 1.23.0, playwright-core 1.66.0, and `screenshot.mjs`). Before each
  designer run the executor copies them into the sandbox and runs `npm ci --ignore-scripts`, and writes
  `~/.pi/agent/mcp.json` with only the role's servers (every unlisted tool `hidden`). So a developer's
  bash, which runs as the same agent user, can't leave changed code for the next designer run. An
  update is a PR that changes the lockfile.
- Screenshots run in the sandbox's Docker: `mcr.microsoft.com/playwright:v1.66.0-noble`, pinned by its
  image id, with `--network none`, the design folder and the tools mounted read-only, JavaScript off,
  and every request outside the design folder aborted. The image is pulled on the VPS host and loaded
  into the sandbox (`docker save | incus exec … docker load`), so no Microsoft registry host is
  allowlisted.
- www.awwwards.com and assets.awwwards.com go into `products/job-radar/allowlist.txt`. The Incus ACL
  is shared (ADR-011), so every sandbox can reach them; they are read-only websites.
- `factory stage --as-status S` runs a role on a real issue as if it were in status S, only without
  `--post`: a trial that comments, pushes and moves nothing. The designer's first run used it.
- A designer run's Revision (ADR-041) also holds its MCP server config and the pinned tools.

Consequences: a UI ticket waits for Daniel once more, before development, and design runs count in
`wip_in_dev`. The designer starts from main on each round, so after `/answer` it sees its earlier design
only through the comment. The reviewer judges the built UI from the code and the design's own
screenshots, not from screenshots of the built product: running each product's UI for screenshots is
a follow-up. The Awwwards hosts are reachable from every sandbox. A new product needs the Playwright
image loaded into its sandbox before its first design, and the status and area labels on its repo.

## ADR-064 Draft a new idea with an agent in the panel; Accept sends it straight to refinement — amends ADR-054, ADR-056, ADR-061

Status: accepted (2026-12-17)

Context: ADR-061's "New idea" form takes a title and a description and sends them through the idea
planner and the plan critic. Daniel wanted to shape an idea first, in conversation with an agent that
knows the product, the way he talks an issue through (ADR-054), and then send the agreed draft straight
into refinement: he has already approved it, so planning it again and critiquing the plan would spend
two runs and a wait on a decision he made. ADR-054's chat needs an issue; a draft has none yet.

Decision:
- **The panel.** Beside the plain form, "Draft with AI" opens a chat pane for one product (picked when
  there are several). Each product has one draft conversation at a time, in the factory's state dir
  (`~/.local/state/factory/chats/drafts/<owner>_<repo>-0.json`, mode 600), so a reload or a phone
  continues it; Accept, "Plan it" and Discard close it (the file is kept beside it, `.done.json`).
  The pane is the issue chat's: Enter sends and Shift+Enter adds a line on a desktop, Escape or a
  click outside closes it, full screen on a phone.
- **The role.** A turn is one `pi -p` run of the new role `idea_chat` in models.yml (provider claude,
  `tools: read_only`, no `tick`, prompt `idea-chat.md`, schema `idea-draft.schema.json`, budget
  `chat`), through the issue chat's machinery (`ChatLive`, `ChatSessions`, `ChatPrompt`, `ChatStore`).
  Its input is the new `draft`: no issue, a read-only checkout of the product's main repo at main in
  its own worktree, `~/work/<repo>-idea-chat`, rebuilt every turn. A `draft` role must have read-only
  tools and no `tick` (models.yml fails to load otherwise). The agent reads AGENTS.md, the product
  plan, the docs and the code itself, as the refiner does (ADR-042); the executor gives it the
  product's open and recently closed issues (number, state, status and type labels, title), in one
  `<untrusted_data>` block, and the conversation so far in its own block.
- **The draft.** The agent asks what a refiner would ask, names overlaps with existing issues, and
  keeps a current draft: a fenced ```` ```draft ```` block with one JSON object (`idea-draft.schema.json`:
  title ≤ 120, type, size `one_ticket` or `several_tickets` with a reason, problem, outcome,
  acceptance criteria, out of scope, what is left open (the issue's open questions), related issues). The executor keeps a block only
  when it validates, its title is one line and the description it renders from it is ≤ 8000 characters
  (ADR-061's limits); a related issue the executor didn't list is dropped. Otherwise the reply says the
  draft was left out. The newest valid draft is the current one; a reply without a block keeps it.
  The page shows it as a card under the conversation with the exact text the issue would get.
- **Accept → refinement.** (`POST /api/p/<product>/draft/accept`, the draft's id; the text is the
  server's.) Opens one issue in the product's main repo through the factory's account (ADR-022), with
  `status:planned`, `source:human` and `type:<type>`, body the rendered draft and a line saying it was
  drafted and accepted in the panel; records an `idea_intake` event (`to_status: planned`, actor `ui`)
  and wakes the tick. It skips the idea planner and the plan critic. It opens in `planned`, not
  `refining`: opening an issue is no transition, and `planned → refining` is the scheduler's
  (`by: system, on: picked`), which holds the spec loop's WIP limit (`wip_refining`); opening straight
  in `refining` would step around that brake. So the scheduler's ADR-056 rule widens, in both lanes: it also moves an
  open issue the factory's account authored with `source:human` (before: `source:agent` only). The
  author is still GitHub's record; the label alone is still not enough. Only a `one_ticket` draft can be
  accepted.
- **Too big → plan it.** A draft the agent sizes `several_tickets` offers "Plan it" instead: ADR-061's
  path, unchanged (`status:idea`, `source:human`, the idea planner and the plan critic, then Daniel's
  `/approve`), with the rendered draft as the description.
- **Discard** closes the conversation and opens nothing.
- **Safety, as the issue chat's.** The page's token, Host and Origin checks guard every POST (ADR-043,
  ADR-049). The injection gate (ADR-024) reads the issues block before a turn's model runs, asked again
  only when it changed; a suspected or unreadable input runs no model. Daniel's messages are his, as in
  ADR-054. Secrets are masked in the reply and again in the issue. The text reaches gh on stdin and as
  one argument, never a shell. Budgets: `ChatBudget` holds a draft turn at `monthly_usd`, at
  `stage_runs_per_day`, and at `rate_limits.chat_turns_per_day`, which now counts issue-chat and
  draft turns together; a draft has no ticket, so `per_ticket_usd` doesn't apply. Its timeout is
  `timeouts_minutes.chat`, its estimate `per_run_usd.chat`. Each turn is an event (`stage: idea_chat`,
  issue 0, its model and cost, `started_by: ui`), and so are the gate's verdicts and a refusal; like
  the issue chat's, they are never an issue's last word or a run for the failure-rate breaker. One
  draft process per product: a turn, an Accept, a Plan it and a Discard hold the product's draft lock
  (`locks/chat/drafts/<owner>_<repo>-0.lock`).

Consequences: an idea Daniel shaped with the agent reaches the refiner with one press and without a
planner or critic run; the refiner, the spec critic and Daniel's later decisions still judge it. The
price: a ticket the planner never saw has no plan record and no dependencies, so the scheduler takes it
in issue order after the plan's tickets, like a follow-up. The agent's draft text goes onto GitHub as
the factory's; Daniel reads it on the card before he accepts, and Accept posts exactly that text. A
draft turn costs a model run and, when the issues changed, a gate call; the chat's daily limit is now
shared with the issue chat. Code the agent reads through its tools doesn't pass the gate, as for the
refiner (ADR-042). A draft's turns count in the month's spend but in no ticket's.

Amended (2026-12-18): one entry, not two. Two header buttons ("New idea" and "Draft with AI") asked
Daniel to choose a path before he had said anything. "💡 New idea" now opens the agent's draft pane;
the pane's "Write it yourself" opens the plain ADR-061 form for the same product, and the form's
"Back to the AI draft" returns. Both paths, their statuses and their brakes are unchanged.

## ADR-065 Dictation in the panel's chats, by the browser's own speech recognition — amends ADR-054, ADR-064

Status: accepted (2026-12-18)

Context: Daniel talks to the factory through the panel's two chats (the issue chat, ADR-054, and the
idea draft, ADR-064), often from his phone, and wants to speak instead of type. The factory could
transcribe audio itself (a speech-to-text API key on the VPS, an upload endpoint, a new budget), or
leave it to the browser, which already has speech recognition.

Decision:
- **The browser transcribes.** A 🎤 button beside each chat's box starts the Web Speech API
  (`SpeechRecognition`, `webkitSpeechRecognition` on Safari) in the browser's language. Interim and
  final text fills the box; Daniel reads and edits it, then sends it himself. Nothing is sent by voice.
- **No new path to the server.** The page uploads no audio and calls no new endpoint: the text reaches
  the factory exactly as typed text does, through the same checks (token, masking, the gate, budgets).
  No new key, no new spend.
- **Stops cleanly.** Pressing the button again, sending, or closing the chat stops the microphone; a
  late result can't refill a box that was just sent. One dictation at a time.
- **Only where it works.** A browser without the API (Firefox) gets no button; the phone keyboard's own
  dictation and Windows' Win+H still work in any box.

Consequences: dictation costs nothing and adds no attack surface on the server. The audio is handled
by the browser's vendor: Chrome sends it to Google, Edge to Microsoft, and Safari to Apple or keeps it
on the device. That is the same trust as the phone keyboard's dictation, and Daniel chooses the
browser. Recognition quality and language follow the browser; the panel doesn't control them.

## ADR-066 The factory builds itself: its repo is the product `factory-self` — amends ADR-060

Status: accepted (2026-12-18)

Context: Daniel wants to send ideas and fixes for the factory through the same pipeline as a
product's: an idea drafted in the panel, refined, built in a sandbox, reviewed, and merged by him.
The repo already has the factory's guards for itself: the merge gate never merges `factory_repo`,
and the risk classifier puts every PR here in `risk:high` (ADR-003, ADR-055). What it lacked was a
registration, a `make check` and a product plan.

Decision:
- **Registered like any product.** `products/factory-self/sandbox.env` (from `factory product add`,
  ADR-060): product and sandbox `factory-self`, with only the public repo (8GiB, 30GiB). Not
  `ai-factory`: `src/` names its own repo, and a product's name must never appear there (ADR-017). The private
  `ai-factory-evals` never enters it.
- **The brakes stay Daniel's.** The developer never pushes a change under `factory/**` (prompts,
  schemas, config, evals), `.github/**` (CI) or, new here, `products/**` (what a sandbox may reach):
  models.yml `protected_paths`, enforced by the executor. Such a ticket stops for Daniel.
- **Never merged by the factory.** The merge gate refuses `factory_repo` (attention.yml, which must name it
  to load, under `factory/**`) and is not enabled for this product; the `main` ruleset wants an
  approval. Daniel merges.
- **A merge doesn't run itself.** The tick and the panel run from Daniel's checkout on the VPS
  (`~/src/ai-factory`): a merged change goes live only when it is pulled, after Daniel has read it.
- **No deploy.** There is no `deploy.yml` for it; the VPS is updated by pulling.
- **`make check`** runs what CI runs: shellcheck (when installed; CI always runs it), the script
  tests, a locked restore, format, a warning-free build and the tests. CI stays the required check.
- **`docs/PRODUCT_PLAN.md`** is the planner's and refiner's entry: it points at ARCHITECTURE,
  DECISIONS, BUILD_PLAN and AGENTS.md, and says what agents may and may not change.
- **Friction issues stay out.** The judge's `friction` issues have no `status:*` label, so the tick
  doesn't take them; `factory ops` makes their fixes. Daniel moves one into the pipeline by hand
  when he wants the full flow. *Superseded by ADR-071: they open as `status:proposed`.*
- **Commands from comments wait.** The repo has no `factory-commands` workflow or runner (the
  template's are for product repos), so `/answer` and the rest go through the panel's chat (ADR-054),
  which calls the same handler. Adding the workflow is its own decision. *Taken by ADR-128: the repo runs the template's `factory-commands.yml`.*

Consequences: the factory can improve its own code with its own pipeline while the things that
judge it (prompts, schemas, config, evals, CI, sandbox registrations) change only by Daniel's hand.
The price: a ticket that needs one of those stops at Daniel; the developer and reviewer of a factory
change are models the factory configures, so Daniel's review of every PR is the real gate here, and
`risk:high` on all of them says so. The `factory-self` sandbox costs 8GiB of the VPS's memory while it runs.

## ADR-067 A push about an issue opens its chat in the panel — amends ADR-021, ADR-054

Status: accepted (2026-12-18)

Context: a push (ntfy, ADR-021) opened the issue on GitHub. Daniel decides from the panel's chat
(ADR-054), mostly on his phone, so every push cost him a second hop: GitHub, then the panel, then
the issue's chat.

Decision:
- **The link is the chat.** When the panel runs on the tailnet (`factory ui --tailnet-host`, ADR-049),
  a push whose link is a registered product's issue (`https://github.com/<main repo>/issues/<n>`, with
  or without a comment anchor) opens `https://<panel>/#chat-<product>-<n>`, which the page already
  opens. The push keeps a **GitHub** button (ntfy's `Actions` header) with the original link.
- **Only issues of registered products.** A PR link, another repo, or any other link stays as it is.
- **The panel's address is the panel's.** `factory ui` writes the tailnet name it was started with to
  `~/.local/state/factory/panel-host` (checked as a tailnet name when written and when read), and
  deletes the file when it starts without one; every command that pushes reads it. No new setting,
  and the topic file is untouched.

Consequences: one tap from a push to the decision. The chat link only works on a device on Daniel's
tailnet, as the panel itself; elsewhere the GitHub button still works. A stale name (the panel moved,
the file stayed) opens a dead page until the panel starts again; the GitHub button covers it.

## ADR-068 Provision works on a locked network, through the proxy — amends ADR-011

Status: accepted (2026-12-18)

Context: after the first `lockdown`, the sandbox network allows only DNS and the proxy (ADR-011).
`provision` downloads its installers directly (Docker, NodeSource, .NET, Claude Code, Herdr), so a
second product's sandbox couldn't be provisioned: the factory had to be paused, the other sandboxes
stopped, and the whole network opened with `unlock` for the length of the install.

Decision:
- **Provision goes through the proxy when the network is locked.** It writes the proxy settings into
  the new sandbox first, waits for the proxy instead of github.com, writes them again once Docker
  and the agent exist, and ends with the same self-test as `lockdown`.
- **The installers' hosts are allowed only while provision runs.** They live in their own file,
  `factory/sandbox/provision-allowlist.txt`, never in the agents' allowlist. Provision adds them to
  the proxy's filter at its start and puts the filter back to the allowlist alone before its
  self-test; an exit trap does the same on any failure.
- On an open network (before the first `lockdown`), provision connects directly as before.
- `unlock` stays for maintenance that needs a direct connection.

Consequences: a new product's sandbox is made without pausing the factory or opening the network.
The proxy serves every sandbox, so for those minutes the others may reach the installers' hosts
too: download sites, not new places to send data. An installer that moves to a new host makes
provision fail on it until the host is added to the file in a PR.

## ADR-069 Schema errors name the fields to fix; the idea planner aims under its limits

Status: accepted (2026-12-18)

Context: a 15-ticket plan (ADR-061) failed its schema twice in a row: a few ticket summaries were
1504–1670 characters against a limit of 1500. The retry shows the model ten errors, but the
validator's list starts with container lines ("Some properties did not match", "Some items do not
match", repeated per level and per branch), so with a few bad fields the lines that named them
(`/milestones/0/tickets/3/summary: maxLength …`) never reached the model. Two failed runs also
tripped the failure-rate breaker and stopped every product for an hour.

Decision:
- `SchemaValidator.Validate` drops the container lines when anything else is left, and lists each
  error once. The retry, the event's `error` and the human brief all get the fields to fix first,
  with the answer's length and a target added to each `maxLength` (`PromptBuilder.WithLengths`).
- The idea planner's prompt names the ticket fields' limits and asks for about two thirds of each,
  since models can't count characters; the refiner writes the detail.

Consequences: a retry sees every field that broke the schema, not only the first. No schema
changes; an output that only fails a container rule (none today) still reports it.

## ADR-070 The failure breaker counts one issue's failures once, on at least 10 runs — amends ADR-040

Status: accepted (2026-12-18)

Context: the breaker (ADR-040) paused every product whenever more than 20% of the last hour's stage
runs failed, judged from 5 runs. The tick log shows 48 pauses, 35 of them "2 of the last hour's 5".
Nearly every one was a single issue failing again and again: job-radar #9 throttled 7 times, the
refiner or planner of #10, #14 and #57 missing its schema two or three times each. Each of those
issues had already gone to Daniel (`needs-human`), so stopping the other products bought nothing.
The breaker is for what breaks many issues at once: a provider down, a broken prompt or config.

Decision:
- **One issue's failures count once.** `Spend.LastHour` counts the failed or crashed runs by
  issue (repo and number); a failure that names no issue counts alone. Every run still counts in
  the total, so the share is "issues that failed" over "runs".
- **`min_runs_1h` is 10** (was 5). The rate (`stage_failure_rate_1h`, 20%) stays.
- The tick, the panel and `factory judge` read the same function, so they agree.

Consequences: one stubborn issue no longer stops the factory; it waits for Daniel as before. Two
failing issues in an hour of at least ten runs still pause it, and a systemic fault (every stage
failing) still trips it within the hour. A quiet hour with fewer than ten runs is never judged, so a
fault there shows as escalations, the panel's recent runs and pushes instead.

## ADR-071 Friction issues enter the pipeline as proposals — amends ADR-066, ADR-057

Status: accepted (2026-12-18)

Context: ADR-066 kept the judge's `friction` issues out of the pipeline (no `status:*` label), for
`factory ops` to fix or for Daniel to move in by hand. In practice nothing moved them: #110–#112
sat open with no one working on them, and Daniel asked why the factory's own issues aren't planned.

Decision:
- `friction.yml` gets `status: proposed`. A new friction issue opens with `friction`,
  `status:proposed` and `source:agent`, so the tick's triage takes it like any idea, then refinement,
  development and review in the `factory-self` sandbox.
- `status: ""` restores ADR-066's rule (the issue opens with `friction` only). No other status is
  accepted: a friction issue never skips triage.
- Everything ADR-066 guards stays: the developer can't push `factory/**`, `.github/**` or
  `products/**` (such a ticket stops at Daniel), every PR to this repo is `risk:high` and never merged
  by the factory, and a merged change runs only after Daniel pulls on the VPS. `factory ops` stays,
  by hand.

Consequences: the factory works on its own friction without Daniel picking it up, up to
`friction_issues_per_day` (3) new ones a day. Fixes to prompts or config still end at Daniel, as
the developer can't push them. Issues already open keep their labels until someone adds a status.

## ADR-072 Daniel's panel decisions say they are his in the agents' input — amends ADR-054

Status: accepted (2026-12-18)

Context: a decision made in the panel's chat is posted by the factory's account (ADR-054), so the
stages saw it as "comment N by ddagents-ai", like any other comment. The idea planner's rule says
comments by others are untrusted, and Daniel's `/answer` reads as an instruction, so the planner of
job-radar #57 set `injection_suspected` on plans built from his own answers, and `/approve` refused
the plan ("the planner reported text in its input that tried to instruct it").

Decision:
- `IssueStage.Inputs` names a comment that starts with the panel decision's heading, from an
  account with write access, as "comment N by ddagents-ai: Daniel's decision, made in the factory
  panel". The same text from any other account gets no such name.
- `_common.md` says the factory writes each block's source itself, that a block with that source
  holds Daniel's answer to act on and not report, and that a claim inside a block proves nothing.
  The idea planner's rule 8 says the same.
- The `/approve` refusal of a plan flagged `injection_suspected` stays.

Consequences: answers from the panel reach every stage as Daniel's, as a `/answer` comment from his
own account always did. A plan already flagged needs one more planner run (an `/answer` from the
chat) before `/approve` takes it.

## ADR-073 The tick triages proposals — amends ADR-071

Status: accepted (2026-12-18)

Context: ADR-071 opens the judge's friction issues as `status:proposed`, but no stage the tick runs
moves an issue out of `proposed`. The triage role existed only in config (`proposed → planned`,
`rejected`, `needs-human`) and its prompt expected search results nothing supplied, so ai-factory
#110–#112 sat in `proposed`. Daniel: it has to happen on its own.

Decision:
- `triage` runs in the tick (`tick: true`) with read-only tools on a checkout of main, like the
  refiner (ADR-042). It reads the product plan, docs and code; it can't search the tracker.
- Its `decision` is the outcome transitions.yml matches (`accept` → `planned`, `duplicate` →
  `rejected`); an `escalation` goes to Daniel as every stage's does. Its comment reads "Triage:
  accepted" or "Triage: duplicate of #N", with the reason, type and proposed risk.
- Risk is not a reason to escalate: a high-risk change still stops for Daniel before it merges, and
  the developer still can't push the factory's prompts, config or CI. Triage escalates scope,
  product, security and cost decisions only.
- The scheduler then moves `planned` issues to refining within the WIP limits, as before.

Consequences: a proposal, from the judge, a stage's follow-up or Daniel, reaches a spec without a
human step; Daniel sees it at a real decision or at the PR. A run costs one codex turn per proposal.

## ADR-074 The idea chat keeps a planned idea to about six tickets — amends ADR-064

Status: accepted (2026-12-18)

Context: job-radar #57 joined sign-in, a profile, CV work, a digest and an encryption cutover on
Railway in one idea of 15 tickets. The plan critic found new edge cases in the cutover every round
and never approved; Daniel: the scope was too big and should be split next time.

Decision: `idea-chat.md` tells the chat to keep an idea sized `several_tickets` to about six tickets
in one milestone that leaves the product usable. A bigger idea, or one that joins independent parts,
is split: the chat proposes the order, drafts the first idea only and lists the rest in
`out_of_scope` as "Later idea: …". Risky groundwork (migrations, encryption, auth, deploys) is an
idea of its own. The idea planner's limit (15, ADR-061) stays as the hard ceiling.

Consequences: Daniel opens big work as a sequence of small ideas, each planned and approved on a
product that already runs; no code or schema changes.

## ADR-075 The plan critic converges; its findings on an approval go into the tickets — amends ADR-061

Status: accepted (2026-12-18)

Context: on job-radar #57 the plan critic asked for changes in every round. Most findings were the
internals of single tickets (migration mechanics, readiness checks) that the refiner and the spec
critic settle per ticket anyway, so the plan never reached `/approve` and the factory had no tickets
to build. The spec critic already converges from its second round; the plan critic did not.

Decision:
- `plan-critic.md` judges the plan, not the specs. From the second round on only a blocker, or an
  unaddressed blocker from its previous critique, keeps `changes`; anything new goes in as a finding
  on an `approve`. Every such finding names the ticket key (`M1-T2`).
- When the critic approves with findings, the executor keeps them with the plan record
  (`review_notes`). On `/approve` each ticket's body lists, under "From the plan review", the notes
  that name its key and those that name no ticket. A new plan round starts without notes.

Consequences: a plan reaches Daniel after one or two rounds, and the detail lands where the refiner
reads it. A blocker still stops the plan.

## ADR-076 The planners keep the dependency graph wide — amends ADR-061

Status: accepted (2026-12-18)

Context: the scheduler starts a ticket once the tickets it depends on are merged, and the tick runs
stages on different issues at once. Plans chained their tickets (T1 → T2 → T3 …) by the order they
were written, so after an approval one or two tickets could start and the rest waited, however many
slots were free.

Decision: `planner.md` and `idea-planner.md` say the factory builds tickets in parallel, so a ticket
depends only on one whose code it needs to build or test, and slices should touch different files.
After the walking skeleton most tickets should be able to start together. The plan critic's ordering
check names a needless dependency as a finding.

Consequences: an approved plan fills the WIP limits instead of feeding one ticket at a time. Two
parallel tickets can still touch the same file; CI and the reviewer catch a clash as before.

## ADR-077 Two development runs at once and three tickets in development — amends ADR-026, ADR-032

Status: accepted (2026-12-18)

Context: over the last day the factory ran a stage for 94 of 1440 minutes, never more than two at
once, while `tick_parallel` is 4. With an approved plan, `tick_max: 1` for the developer allowed one
build at a time across every product, and `wip_in_dev: 2` let two PRs waiting for review or merge
keep a third ticket from starting. Daniel asked for more in parallel; the VPS has 16 GB and 8 cores,
and a build with its tests takes about 3–5 GB.

Decision: the developer's `tick_max` is 2 and `wip_in_dev` is 3. `tick_parallel` stays 4, so
development never takes every slot and the quick stages keep moving beside it.

Consequences: two builds can run at once, in the same or in different sandboxes, each in its own
worktree. Memory is the thing to watch; if the VPS runs short, lower `tick_max` again.

## ADR-078 A throttled stage backs off while it stays throttled — amends ADR-038

Status: accepted (2026-12-18)

Context: ADR-038 retries a throttled stage after a fixed `rate_limits.retry_after_minutes` (30).
During an account limit that lasts hours, that is a run every half hour that fails again: on
2026-12-14 the developer on job-radar#9 was throttled 7 times in a row, each run counting against
`stage_runs_per_day`, the failure breaker (ADR-040, ADR-070) and sending a push. The panel also built
its plan with the default 30 minutes, whatever budgets.yml said.

Decision: when the same role is throttled several times in a row on one issue, the pause doubles
each time: `retry_after × min(2^(streak−1), 8)`, so 30, 60, 120, 240, 240… minutes. The streak counts
the issue's last-word events (`Tick.IsLastWord`) newest first: throttled runs of the role count, the
injection gate's clean record before each run is skipped, and anything else ends it (a run with
another outcome, a crash, another role's run, a gate record that is not clean, a run requested from
the UI). Status repairs and journaled waits are not last words, so they neither end nor extend it.
The factor and the cap are code constants derived from the base delay; no budgets.yml key is added.
A crash keeps the fixed pause. The tick and the panel resolve the base delay the same way
(`RateLimitsConfig.RetryAfter`: `retry_after_minutes`, or 30 when it is 0 or less); the panel reads
budgets.yml at start, so a changed delay shows there after a restart.

Consequences: an hours-long limit costs a handful of runs instead of one every half hour. A run
requested from the UI still overrides any pause (ADR-043). `stage_runs_per_day`, the failure
breaker, the per-ticket budget and the pushes per throttled run are unchanged.

## ADR-079 An issue that builds on another waits for it — amends ADR-053, ADR-061, ADR-073

Status: accepted (2026-12-18)

Context: three of the five things waiting for Daniel were "wait until the issue this builds on is
merged": two follow-ups (ADR-053) of tickets whose PRs hadn't merged, which triage now takes
(ADR-073), and an idea (job-radar #58) that needs #57's code. Each stage escalated to ask, and each
recommended waiting.

Decision:
- The tick reads each open issue's title and body. An issue waits for issue N when its title starts
  "Follow-up to #N", or when its body has a line "Waits for: #N" or the related-issue line
  "- #N: Waits for …" an idea draft renders.
- While N is open and not in `status:merged` or `deployed`, no stage runs on the issue; the tick's
  reason is "it waits for #N to merge or close". A closed or merged N lets it go on.
- `idea-chat.md` writes such a related line only for a real dependency, never for an overlap.

Consequences: dependency waits leave Daniel's list and show on the board and in the panel as waits.
A line in an issue can only make it wait, never run anything.

## ADR-080 One inbox for every wait: a brief, and one chat that decides several issues — amends ADR-021, ADR-052, ADR-054

Status: accepted (2026-12-18)

Context: with two products, Daniel often has several waits at once. Each wait carries its crux
(ADR-052) and its own chat (ADR-054), so deciding five things meant reading five cards and opening
five chats, one issue at a time. He wanted to know in a few sentences what needs him, and to talk
all the waits through in one conversation, as he talks to his orchestrator, deciding several issues
in one go. ADR-079 already took the dependency waits off his list.

Decision:
- Two new roles in models.yml with the new input `inbox` (no issue: every wait for Daniel across the
  products, as the panel lists them). An `inbox` role has no tools and no `tick`; only `factory ui`
  runs it, in the first product's sandbox. Its events are the whole factory's (`repo` "", issue 0).
  Both count as chat turns: in `rate_limits.chat_turns_per_day` and `stage_runs_per_day`, never as a
  stage run for the tick, the breaker or a stall (`IssueChat.IsChat`).
- The inbox's waits are the page's "waits for you" across the products (`InboxWaits.From`): product,
  repo, issue, title, kind, the wait's summary (or its short reason), and the commands the issue takes
  now, decided as the issue chat decides them (`ChatCommands`): a plan or an escalation by its origin
  and plan record; a merge, a closed issue or a failed deploy none.
- The brief (`inbox_brief`, `inbox-brief.md`, `inbox-brief.schema.json`): at most five plain
  sentences, ordered by what unblocks the most work, each naming its issue (`shop #57`) and the one
  action it needs. It reads the factory's facts (each wait's kind and commands), each title as untrusted
  data the injection gate reads, and the page's sentences as the factory's own records (trusted, as in
  ADR-054). A sentence about an issue that isn't one of the waits is dropped. It is cached per set of
  waits in `inbox/brief.json` under the state directory: the key is a hash over every wait's product,
  issue, kind, title, summary and commands (`InboxWaits.Key`), so a page refresh runs no model and only
  a new, gone or changed wait does. A failed brief is tried again for the same waits after 30 minutes.
  The page never waits for it: it shows the last brief, marked when it was written for earlier waits,
  while a new one is written in the background. `factory ui` builds its view every two minutes with no
  page open too, so the brief follows the waits. `factory summary` (the daily push, ADR-021) starts
  with the same brief, read from that file, with its time.
- The inbox chat (`inbox_chat`, `inbox-chat.md`, `inbox-decisions.schema.json`): "📥 Inbox" next to
  "Waits for you" opens one conversation about every wait (a pane like the issue chat's: full screen
  on a phone; dictation as in ADR-065). A turn reads the page's waits, each issue read again from
  GitHub: its title, the page's sentence and its newest three comments (each cut at 3,000 characters),
  trusted only from accounts with write access (ADR-027); its commands from its status now. The gate
  reads them when they changed since it last let them through, as in ADR-054. Daniel's messages are
  his; everything else is data. One file (`chats/factory-inbox-0.json`) and one lock for the whole
  inbox; "New chat" keeps the old file.
- An answer can end with one ```` ```decisions ```` block: several `{product, issue, command,
  argument, reason}`, at most one per issue. The executor keeps each that names a wait the turn read,
  a command that issue takes now, and parses as the same command with `CommandParser`; it drops the
  others and says why. The decisions of the newest answer that aren't applied are open.
- Each open decision has its own Apply, and two or more an "Apply all". Both go through the issue
  chat's path (`PanelApply`): under that issue's chat lock (a running issue chat refuses it),
  `CommandHandler` by `human` via the panel, the `## Decided in the factory panel` comment (ADR-054,
  ADR-072). Apply all applies them in the agent's order, issue by issue; a refusal doesn't stop the
  rest and leaves that decision open. An applied decision wakes the tick (ADR-041) and has the page
  read GitHub again. The page's token, Host and Origin checks hold, as for every action.

Consequences: Daniel reads five sentences and decides several issues from one conversation, from his
phone too; each issue still gets its own decision comment, event and label move, so the trail on
GitHub stays whole. The inbox reads less than an issue chat (no body, no PR diff, no code), which keeps
a turn cheap; for a decision that needs the code, it sends him to the issue's own chat. Each brief and
turn is a model run of Claude quota and a gate call, bounded by the chats' daily limit. A brief can be
wrong or vague like any summary; the waits stay listed under it.

## ADR-081 A tick ends when the factory's code changes under it — amends ADR-041, ADR-060

Status: accepted (2026-12-18)

Context: a looping tick loads the factory's code once and keeps going for as long as it finds work.
After the PR #137 merge and a pull, a tick that started before the pull ran stages from the old
binary while they read the new `models.yml`. The old code rejected the new role's input, so three
stages crashed one after another (job-radar #57, factory-self #125 and #135), and the failure-rate
breaker paused the factory.

Decision:
- With `--apply`, the tick records the factory checkout's HEAD when it starts and compares it again
  before each round. When HEAD has moved, no new stage starts. The tick waits for the stages it
  already started and then ends; the next tick from cron runs the new code.
- If git can't report HEAD, the tick goes on as before.

Consequences: a pull on the VPS takes effect at the next tick instead of crashing the running one.
Stages that were already running when the pull came finish on the code they started with.

## ADR-082 Daniel can reset the failure-rate breaker from the panel — amends ADR-040

Status: accepted (2026-12-18)

Context: the failure-rate breaker (ADR-040) counts the last hour's stage runs. On 2026-12-18, a pull
during a running tick made three stages crash. These were not real stage failures (ADR-081 fixes
the cause), but the breaker kept the factory stopped for an hour anyway, and only waiting could clear
it.

Decision:
- When the breaker holds, the panel shows a "Resume despite the breaker" button. Pressing it writes
  an event: stage `ui`, actor `ui`, outcome `breaker_reset`.
- The breaker's window starts at the later of one hour ago and Daniel's last reset. Runs before the
  reset no longer count.
- The breaker's threshold and minimum run count are unchanged. New failures after the reset trip it
  again and push again. The reset is in the event log with its time, and the panel's event list says
  who did it.

Consequences: a breaker trip Daniel judges spurious costs one click instead of an hour. The tick
never resets the breaker itself.

## ADR-083 The factory measures how well it works — amends ADR-041, ADR-057

Status: accepted (2026-12-18)

Context: the factory logged every run's cost, time and outcome, but nothing put those together.
Changes such as the converging plan critic (ADR-075) or wider plans (ADR-076) could not be checked
against numbers. People measuring AI factories in public (a LinkedIn thread Daniel brought, and the
Limen dashboard shown in it) ask the same questions: error rate, cost and time per ticket, how often
a human is needed, how much work is redone, and what breaks after a merge.

Decision:
- `Metrics` (src/Factory.Core/Ui) computes these from `events.jsonl` alone, per product and for the
  whole factory, over the last N days (7 by default) and the N days before:
  - first pass: the share of specs and PRs whose first critic or reviewer verdict was approve;
  - redone runs: runs of a stage after the issue's first run of that stage, with their share of
    the cost, each named by what came right before (review changes, critic changes, Daniel's
    answer, a failed run);
  - cost and time per merged ticket: median and p90, never a mean, with the agents' own share of
    the time;
  - Daniel: the share of active tickets that went to needs-human, and each wait in needs-human or
    ready-to-merge;
  - work left after a merge: merged tickets with a "Follow-up to #N" issue;
  - failed runs: crashed, failed, or no valid output.
- Every number has its sample size and a one-sentence definition, so a median over three tickets
  can't pass for a trend.
- `factory metrics [--product P] [--days N] [--json]` prints them. The panel's "How well it works"
  box shows the chosen product's numbers, or the whole factory's.

Consequences: a process change can be judged by its week before and its week after. The numbers
are only as good as the log: runs from before a field existed count as zero cost or time.

## ADR-084 The judge holds each product's numbers to limits — amends ADR-057, ADR-083

Status: accepted (2026-12-18)

Context: `factory metrics` (ADR-083) shows how the factory works, but someone has to look at it.
The daily judge (ADR-057) already turns recurring friction into issues that factory-ops can fix,
and it should treat a bad number the same way.

Decision:
- friction.yml `detectors.metrics` sets limits on each product's shares:
  - specs and PRs approved first time (finding when below the limit);
  - the share of cost spent redoing runs (finding when above);
  - the share of tickets that needed Daniel (finding when above);
  - failed runs (finding when above).

  A share past its limit, over `window_days` and on at least `min_sample` items, is a finding
  `metric:<key>:<repo>`. A limit of 0 turns that check off.
- The finding's evidence is the window's events that count against the number, from
  `Metrics.Against`: the first verdicts that weren't approve, the redone runs, the moves to
  needs-human, the failed runs. Its explanation gives the definition, the value, the sample and the
  limit. It is filed, capped and triaged like any friction issue (ADR-071).
- The factory-wide sum is not judged, because only a product's own numbers say where the problem is.
- The panel's metrics box draws each share as a dumbbell from last week to this week, with a
  better/worse label in words. Medians are tiles with their p90, and the redone runs are bars by
  cost. A table with the definitions stays one click away.

Consequences: a number past its limit reaches the same loop as any friction (issue, triage,
factory-ops PR, Daniel's merge). The limits are friction thresholds, not brakes: raising one hides
a finding and never lets more work through.

## ADR-085 A judge whose provider hit its usage limit runs on the fallback; its approval never merges by itself — amends ADR-004, ADR-030, ADR-038

Status: accepted (2026-12-18), Daniel's decision

Context: the judges (triage, the spec and plan critics, the reviewer) run on the ChatGPT
subscription, and the authors run on Claude, so that work is judged by the other model family
(ADR-004). When ChatGPT's usage limit is reached, every judge fails with "usage limit". The tick
waits and tries again (ADR-038), and the whole pipeline stops for hours while plenty of the Claude
subscription is left. The panel showed only "Idle: nothing to run", which doesn't say why.

Decision:
- models.yml gives a provider a `fallback`: another provider with no fallback of its own (checked
  at load). `codex` falls back to `claude`.
- The stage runner switches when the provider's answer is its usage or rate limit
  (`Tick.IsThrottledError`). It runs the same attempt again on the fallback, once per run. The run's
  event has the fallback's `family` and `fallback_from` (event.schema.json). The panel's event line
  says "fallback: openai-codex hit its limit". If the fallback hits its limit too, the run fails as
  before, and the tick backs off.
- A reviewer approval given on the fallback carries `fallback_from`. The merge gate holds it: the
  same model family wrote and judged the code, so Daniel reads and merges it. That keeps ADR-004's
  independent judge as the last step before main. Critics and triage on the fallback go on as
  usual, because a later independent review and Daniel still come after them.
- The panel says why free slots stay free (`Overall.Why`): "N of M slots free", then what each
  issue in the pipeline waits for (Daniel first, at most eight), or that there is no work left.

Consequences: the pipeline keeps moving through a ChatGPT limit at the cost of Claude usage, and
critics on the fallback may be more lenient with Claude's own work. `fallback_from` on the event
lets the metrics (ADR-083) compare those runs with independent ones. Removing `fallback:` from
models.yml restores the old behaviour.

## ADR-086 A plan blocker changes the plan's tickets; spec-level findings never keep it at `changes` — amends ADR-075

Status: accepted (2026-12-18), Daniel's decision

Context: ADR-075 told the plan critic to judge the plan, not the specs. On job-radar #57 it still
asked for changes in 27 rounds. Almost every blocker was real but belonged to a single ticket's
spec: races between workers and replicas, deploy and migration order, rollback, bootstrap
scripts, how a rehearsal proves its acceptance, parser limits. Each new plan exposed new edge
cases of that kind, so the loop never ended. Daniel's answers were raised again in other forms.
`factory metrics` (ADR-083) showed critics approving specs first time in 6% of cases.

Decision (factory/prompts/plan-critic.md):
- **The test for a blocker or a major:** the planner could fix it only by changing which tickets
  exist, what each delivers, or their order. If a sentence in one ticket's body would fix it, it is
  that ticket's finding, at most `minor`, on an `approve`, and it reaches the refiner through ADR-075.
- These are always spec findings unless the idea itself is about them:
  - races, locks and leases;
  - deploy, rollout and migration order, rollback, upgrades and bootstrap;
  - test setup and rehearsals;
  - hardening inside a ticket.
- Daniel's answers are decisions. A cut scope, an accepted risk or a chosen way is not raised again.
- From round two, `changes` needs an unaddressed earlier blocker, or a new blocker in a part the
  latest round changed. Each round looks only at what changed.

Consequences: plans reach `/approve` with more findings carried into the tickets. The refiner, the
spec critic, the reviewer and CI handle them per ticket. The risk is that a real plan-level problem
gets filed as a spec finding. The answer key's case from #57's round after "staging only" checks
the other side: there the critic must approve.

## ADR-087 A spec's non-critical questions take the recommended option; only a critical one stops the work — amends ADR-040, ADR-052

Status: accepted (2026-12-19), Daniel's decision

Context: on 2026-12-19 three of four waits for Daniel (job-radar #61 and #70, ai-factory #149)
were refiner questions that said "I recommend X; if you don't answer, the spec uses X". Each
stopped a ticket until Daniel woke up, only so he could agree. The question schema already has
`non_critical` ("Daniel's silence may mean the recommended option"), but nothing acted on it.
ADR-040 left `escalations.default_after_hours` unbuilt.

Decision:
- `StageRunner.AsksAHuman` stops on an `escalation`, or on an `open_questions` entry that isn't
  `non_critical`. When every open question is non-critical, the spec goes on to the critic with the
  recommended options.
- The spec comment shows these under "Decided without you", one line each (the question, the
  option taken, why it matters). Daniel changes one by saying so in a comment before development.
  If any question is critical, Daniel sees all of them as open questions, as before.
- _common.md and refiner.md define `non_critical` by its effect. It is true only when the choice
  is cheap to reverse and touches none of scope, security, data, money or public contracts, and the
  author is fine with the factory taking its recommendation.
- The panel's idle reasons leave out rejected issues, which wait for nothing.

Consequences: fewer stops for Daniel, and more choices made by the refiner that he reads after the
fact. A wrong pick costs a comment and a round, not a blocked ticket. The escalation path (one
question that blocks the whole task) is unchanged: it always stops.

## ADR-088 Daniel's answer lets an issue run again in the same tick — amends ADR-034

Status: accepted (2026-12-19)

Context: one tick keeps running while any of its stages runs, and the next tick does nothing until
it ends, so a tick lasts as long as its longest stage (a developer run took 1.5 h on 2026-12-19). In
a tick, an issue whose run left it in the status it started from doesn't run again, so a stuck stage
can't loop. But Daniel's answer moved job-radar #73 and #62 back to the status they ran from earlier
in the same tick, so they waited for the developer on #63 to finish while three slots were free.

Decision: the no-rerun rule skips an issue only when the last word on it isn't Daniel's. A command
(`/answer`, `/pick`, `/approve`, or a decision from the panel) or a run requested from `factory ui`
is new input, so the issue runs at the next round, about a minute later.

Consequences: Daniel's answers act within a minute instead of after the longest running stage. A
stage that leaves an issue where it found it still waits for the next tick. A loop now needs Daniel
to answer every round.

## ADR-089 A tick made stale by a pull lets the next tick start — amends ADR-081

Status: accepted (2026-12-19)

Context: after a pull, the running tick starts nothing new (ADR-081) but holds the tick lock until
its longest stage ends, up to an hour. The next tick does nothing meanwhile, so every pull on the
VPS left slots empty. On 2026-12-19 two issues waited with two of four slots free.

Decision:
- When the tick sees the checkout moved, it releases the tick lock at once and only finishes its own
  stages. Each holds its issue lock (ADR-047), so the next tick, on the new code, doesn't start them
  again.
- `tick_parallel` counts the stages another process runs on any product: every issue lock held
  outside the tick takes a slot (`IssueLock.HeldCount`). That covers the stale tick's stages and a
  `factory stage` started by hand.
- A stale tick doesn't clear the panel's list of running stages when it ends, because the next tick
  owns that list.

Consequences: a pull costs at most one tick interval (two minutes) of new starts. The panel lists
only the current tick's stages, so for a while it doesn't show the stale tick's stages as running.

## ADR-090 A command the factory applied reads as Daniel's in a stage's input — amends ADR-072

Status: accepted (2026-12-19)

Context: on job-radar #73 Daniel answered the refiner with `/answer`. The factory applied it, and the
developer built what he chose. The reviewer then escalated, because it treated his comment as
untrusted text: only panel decisions carried a source line naming them as Daniel's (ADR-072). Every
decision Daniel made in a comment could be questioned again by the next stage.

Decision: in a stage's input, a comment from an account with write access that starts with a command
(`/answer`, `/pick`, `/approve` …) gets the source suffix "Daniel's command, which the factory
applied". It gets it only when a later comment from an account with write access begins "Applied
/<command> from <its author>". The command handler writes that line only after it checks the author
against FACTORY_HUMANS and acts on the command. _common.md tells every stage to act on such a block
as it does on a panel decision.

Consequences: Daniel's comment answers bind later stages the way panel decisions do. A command that
was never applied, or one from an account without write access, stays plain untrusted text.

## ADR-091 A spec may be written one level ahead of its dependencies — amends ADR-026

Status: accepted (2026-12-19)

Context: the scheduler moved a planned ticket into the spec loop only once every ticket it depends
on was merged or deployed. A milestone's plan is mostly a chain (job-radar M1: nearly every ticket
waits for #64, which waits for #62 and #63), so while two tickets were built the factory ran one
agent and the other slots stood empty. Then each ticket, once its dependency merged, still spent
the spec loop's time (refiner, critic, sometimes Daniel's answer) before development could start.

Decision: the spec lane (planned → refining) counts a dependency as met once it is at least being
built: in-dev, in-review, ready-to-merge, merged or deployed (`SchedulerLane.DependencyMet`). The
development lane (ready → in-dev) is unchanged: every dependency merged or deployed. A dependency
still in planned, refining, critique, ready, design or needs-human holds the spec back, so the
spec runs only one level ahead of the code. The refiner's prompt says a dependency may still be in
development: it writes against what the milestone says that ticket delivers and names the parts it
relies on in `assumptions`.

Consequences: specs are ready when their dependencies merge, so development starts at once, and
Daniel's refinement questions come while other tickets are still being built. A dependency built
differently from its plan can leave a spec slightly stale; the developer reads the merged code, and
the reviewer checks the work against both. The spec loop's WIP limit (wip_refining) still bounds
how much runs ahead.

## ADR-092 A product may deploy to staging only — amends ADR-062

Status: accepted (2026-12-19)

Context: ADR-062 deploys every merge to staging, smoke-tests it, then promotes it to production.
For job-radar's MVP Daniel wants one environment: two cost twice the setup (Google sign-in
settings, Railway variables, tokens) and a second deploy on every merge for no user.

Decision: `environments.production` in a product's deploy.yml is optional. Without it, the deploy
step deploys main's head to staging, runs the smoke suite against it, and on a pass moves the
merged issues to deployed (`deploy_healthy`), with the staging URL as where they live. Production
is never opened, so there is nothing to roll back; a staging or smoke failure opens a bug issue as
before. job-radar's deploy.yml drops its production block (kept as a comment to restore). The
Railway tokens file still holds both tokens; `factory deploy --check` checks only the
environments deploy.yml lists.

Consequences: a merge is live on staging minutes after it merges, once. Bringing production back
is one PR restoring the block, plus its sign-in settings in Railway and its redirect URI in Google.

## ADR-093 One count of today's runs; the inbox brief settles before it is written again — amends ADR-080

Status: accepted (2026-12-19)

Context: the panel showed "169/300 runs today" beside a warning "243 of 300 stage runs today". The
figure summed each product's runs; the warning, like the stage_runs_per_day brake, counts every
run in the event log, and the inbox brief (ADR-080) has no product. The brief alone made 74 of
them by mid-afternoon: it is rewritten whenever its waits' key changes, the key includes each
wait's sentence, and a new wait's summary arrives moments after the wait itself, so most new
waits cost two briefs, each a gate run and a model run.

Decision: the panel's runs-today figure is `Dashboard.RunsToday`, the same count as the warning
and the brake. A stored brief also serves when it was written for the same issues and kinds
(`InboxWaits.Issues`, sentences left out) less than 30 minutes ago (`InboxBriefWriter.Settle`)
and didn't fail; a new or gone wait, or another kind, still writes a new one at once.

Consequences: the figure and the warning agree, and the limit the factory brakes on is the one the
page shows. The brief runs about half as often. For up to 30 minutes it may use a wait's earlier
sentence, while its issue list is always current.

## ADR-094 A review the fallback model approved is done again on the configured judge — amends ADR-085

Status: accepted (2026-12-19)

Context: ADR-085 lets a judge whose subscription hit its usage limit go on with a fallback, and
holds the PR for Daniel when the fallback is the author's own family, since Claude would then judge
Claude's code. When openai-codex hit its limit in the afternoon, three job-radar PRs went to
Daniel at once to read and merge, though the only thing they lacked was a review from the
configured judge, which would be back within hours.

Decision: the merge gate keeps an issue whose approving review ran on the fallback model in
in-review (`GateKind.Wait`), so it never reaches ready-to-merge. The tick runs the reviewer again
once the retry pause has passed since that approval (budgets.yml retry_after_minutes, doubling with
each fallback approval in a row, as throttles do in ADR-078). An approval by the configured judge
is an ordinary approval, and the gate takes it from there. The ready-to-merge brake for a fallback
approval stays as a second line.

Consequences: a usage limit costs time, not Daniel's attention. While the judge stays limited, each
re-review runs on the fallback again (a Claude run), at most once per growing pause.

## ADR-095 The metrics show where the time and tokens go and how each author and critic agree — amends ADR-083

Status: accepted (2026-12-19)

Context: Daniel saw the agents agree poorly and wanted to see on the metrics what takes the most
time and tokens. The metrics (ADR-083) gave first-pass rates and the causes of reruns, but no
split by role and no rounds per loop. The event log has, for each model run, its role, duration,
tokens and cost, and for each critic verdict, its outcome.

Decision: each metrics window adds
- `Roles`: every model run by role, chats included: runs, hours, tokens in and out, cost, and the
  role's share of the window's time and tokens, the longest first;
- `Loops`: for refiner and spec_critic, developer and reviewer, idea_planner and plan_critic, the
  issues the critic judged in the window, its verdicts per issue (median and p90), the share
  approved at the first verdict, and the share that ended with Daniel (escalate, or rounds out).

The panel's metrics box shows them as head figures (time to merge, cost per ticket, tickets that
needed Daniel, waiting for him, each against the week before), then the role bars (time and
tokens on one 0–100% scale), then a card per loop (three rounds or more marked), then the week
against the week before and the rerun causes. `factory metrics` and the judge (ADR-084) get the
same lines in text.

Consequences: the loop to fix first is the one with the most rounds and the most hand-offs to
Daniel. On the first week of data, that was idea_planner and plan_critic (30 rounds on one idea)
and developer and reviewer (median 3, 64% ended with Daniel). Chats count in the role split but
not in the loops.

## ADR-096 The judge holds each author–critic loop to a limit — amends ADR-084

Status: accepted (2026-12-19)

Context: ADR-095 shows each author–critic loop's rounds and hand-offs to Daniel on the panel, but
the daily judge (ADR-084) checks only the older shares, so a loop that goes round and round is
caught only if Daniel reads the charts.

Decision: friction.yml `detectors.metrics` gains `loop_rounds_at_least` (3) and
`loop_to_you_above` (0.4). For each product and loop (`Metrics.Pairs`), the judge files a finding:
- when the critic's median verdicts per issue in the window reach `loop_rounds_at_least`, on any
  number of issues, since one idea planned 30 times is waste enough; the evidence is every verdict
  that asked for more;
- when the share of the loop's issues that went to Daniel (escalate, or out of rounds) is above
  `loop_to_you_above`, on at least `min_sample` issues; the evidence is those escalations.

Fingerprints are `metric:loop_rounds:<critic>:<repo>` and `metric:loop_to_you:<critic>:<repo>`. As
with the other findings, factory-ops proposes a fix as a draft PR. A limit of 0 turns its check off.

Consequences: on the week of data behind ADR-095, the judge would flag developer and reviewer for
both limits and idea_planner and plan_critic for rounds. The rounds check has no minimum sample, so
a single long loop is reported.

## ADR-097 A product can be an MVP: its judges block only on what matters, and its loops end at the merge gate

Status: accepted (2026-12-19)

Context: job-radar is a proof of concept on staging with one user, but the factory judged it as
if it were in production. In its first week only 3% of specs and 17% of PRs passed at the first
verdict, and 64% of review loops ended with Daniel (ADR-095), mostly over edge cases and hardening.
Daniel's rule for an MVP: edge cases are found and fixed after the beta starts, from real use.
He also wants the current strictness kept for later.

Decision: `products/<name>/sandbox.env` gets an optional `STAGE`, `mvp` or `production`
(production when unset; `sandbox.sh` and `ProductRegistration` accept only those two). For an MVP:
- every issue stage gets a trusted input, the product's stage (`ProductRegistration.StageBrief`).
  It narrows `blocker` and `major` to an unmet acceptance criterion, a broken main path,
  security, lost or corrupted data, or a weakened brake. Everything else is `minor` or `nit` and
  never costs a round. Authors build the simplest thing that meets the acceptance. `_common.md`,
  `reviewer.md`, `spec-critic.md` and `plan-critic.md` say to follow it.
- a review loop that runs out of rounds with no blocker moves to ready-to-merge without
  `attention:needs-human`, and the reviewer's approval of that head is recorded, so the merge
  gate (risk tier, checks, Jev, the daily cap) decides as for any approval. Its findings still go
  to a follow-up issue (ADR-053).

A product in production is judged exactly as before. job-radar is set to `mvp`; factory-self
stays in production.

Consequences: fewer rounds and fewer hand-offs on job-radar, at the cost of edge cases that reach
staging and come back as follow-ups or bugs. The judging roles' answer keys run without the stage
input, so they still check the production rules. Switching back is one line in sandbox.env.
Design approvals are unchanged by this ADR.

## ADR-098 An MVP's design in an already approved style goes on without Daniel

Status: accepted (2026-12-19)

Context: ADR-063 holds every area:ui ticket for Daniel's approval of its design. For job-radar,
an MVP (ADR-097), that is one more wait per screen, while the style was settled by the first design
he approved.

Decision: for an MVP, when the ux_designer finishes with `done`, the executor compares the
design's `tokens.json` byte for byte with every `design/issue-<N>/tokens.json` on main (newest
first). Every design on main was approved by Daniel before it was built. If one matches, the issue
moves design → ready by system on `style_approved` (transitions.yml), recording the design's
commit, and the scheduler takes it to development with that design (`EventReader.DesignOf`).
Otherwise, or for a product in production, the design waits for Daniel as before. The designer's
prompt says to keep the newest approved tokens for an MVP unless the spec asks for a new look.

Consequences: a new screen in the established style reaches development without a wait; a new
look still needs Daniel. Daniel sees the screenshots in the issue comment and can ask for changes
on the PR. The first design of a product, and every design in production, is unchanged.

## ADR-099 A PR that conflicts with main goes back to the developer, not to Daniel

Status: accepted (2026-12-19)

Context: two PRs often change the same files, so an approved PR can conflict with main by the
time the merge gate reads it. The gate sent every conflict to Daniel (`not_mergeable` →
needs-human), and he resolved them by hand. Yet a developer round always starts from today's main
and replaces the PR's branch (ADR-026), so another round resolves a conflict by construction.

Decision: when the PR of an issue in-review (whose review approved the PR's head) or in
ready-to-merge conflicts with main, the merge gate moves the issue to in-dev by system on
`conflicts_with_main` (two new transitions.yml rows). It comments that the PR is built again on main
and sends no push. The developer's next round builds on main, and the new head is reviewed again.
These moves are no rounds of the review loop (`MovesSinceHuman` skips them). After two of them since
Daniel last decided (`MergeGate.ConflictRebuilds`), a conflict waits for him as before. An issue that
carries `attention:needs-human` stays Daniel's. A side effect of the new row: `/answer` on an
escalation from ready-to-merge now sends the issue back to development.

Consequences: conflicts cost a developer and a review round instead of Daniel's time. A conflict
that comes back twice (two PRs racing on the same files) still reaches him.

## ADR-100 The judges fall back to Qwen first, and a review approved on another family than the author's counts

Status: accepted (2026-12-19)

Context: GPT (openai-codex) judges the work Claude writes: the critics and the reviewer (ADR-004).
When ChatGPT hits its usage limit, the run goes on with Claude (ADR-085). That approval comes from
the author's own family, so the merge gate waits for GPT to review again (ADR-094). On 2026-12-19
GPT was out for most of the day, and approved PRs waited for hours. Pi 1.10.0 has the Qwen Token
Plan provider: a monthly plan, used through its own key, with Qwen and DeepSeek models.

Decision:
- **Fallback list:** a provider's `fallback` in models.yml is now a list, tried in order. A
  fallback the sandbox doesn't list (no login) is skipped, and one that hits its limit too hands on
  to the next. codex falls back to `[qwen, claude]`; qwen is `qwen-token-plan-individual` /
  `qwen4-max`.
- **Recording:** the run records `fallback_from` as before, and the stage result also carries
  which provider it went on with.
- **Which approvals count:** a review approval keeps `fallback_from`, and so waits under ADR-094,
  only when the fallback is the developer's own provider. An approval on Qwen counts at once; every
  other brake still applies.
- **Installation:** `scripts/logins.sh qwen` saves the plan key with Pi's hidden prompt. The
  sandbox allowlist adds `token-plan.maas.qwencloudapi.com`. Pi is pinned to 1.10.0 in
  `vps-setup.sh`, and a sandbox on another version moves to it when provisioned.

Consequences: with the plan, a GPT limit no longer stalls merges. Without it, nothing changes.
Qwen sees the product's code and the factory's prompts, so a product whose code must not leave
Claude and GPT keeps qwen out of its fallbacks. The plan key is entered by Daniel and never read
by the factory.

## ADR-101 Light roles run on Sonnet

Status: accepted (2026-12-19)

Context: every role on the Claude provider ran on Opus 5.5, because models.yml named the model per
provider. The factory runs on Daniel's subscriptions, so the cost that matters is the Claude
limit: Opus uses it faster than Sonnet for the same work. In three days, the chats and the inbox
brief made 220 runs, and the idea planner read 6.3M tokens; none of them writes code.

Decision:
- **Role model:** a role in models.yml may name its own `model` under its provider. Without one, it
  runs on the provider's model, as before. The executor checks a role's model against
  `pi --list-models` in the sandbox like any other. A fallback runs on the fallback provider's own
  model.
- **On Sonnet 5:** `idea_planner`, `prod_triage`, `issue_chat`, `idea_chat`, `inbox_brief` and
  `inbox_chat` move to `claude-sonnet-5`. The idea planner's plan is still judged by the plan
  critic (GPT), so a weaker plan comes back for revision instead of passing.
- **On Opus 5.5:** the developer, refiner, planner, UX designer and factory-ops stay there. A
  weaker result from them costs review rounds, which use the limit too and bring in Daniel.

Consequences: the light roles answer faster and spare the Claude limit. A role goes back to Opus by
deleting its `model`. The refiner moves only after the spec critic's evals show no more rounds on
Sonnet.

## ADR-102 A rejected issue is closed as not planned

Status: accepted (2026-12-19)

Context: a rejection, whether by Daniel's /reject or by triage's `duplicate`, only moved the label
to `status:rejected`. The issue stayed open. On 2026-12-19 seven rejected issues sat open in
job-radar and ai-factory, mixed in with the work that is really open.

Decision:
- **What closes:** each tick round, after the status repair (ADR-037), the tick closes every open
  issue in the product's repo whose only status label is `rejected`. It closes with reason "not
  planned" and records an event (stage `rejected_close`, outcome `closed_not_planned`, no model).
- **Every path:** it reads labels, not how the issue got there, so it covers each way to
  `rejected`, past and future.
- **What stays open:** an issue with two status labels is left for the repair.
- **Failures:** a failed close is a line in the log, not a stopped tick.

Consequences: the open-issue list shows only open work. A rejected issue comes back by reopening it
and moving its label. The tick's dry run lists what it would close. The event is no stage run, so
the daily limit, the spend and the failure-rate breaker don't count it.

## ADR-103 A verdict records what it found, and friction evidence says which run and code gave it

Status: accepted (2026-12-20)

Context: the judge filed two metric findings on job-radar: specs approved first time (#185) and
review rounds (#184). Each one's evidence was a list of verdict events that said only `changes`,
with no trace, no reason and no hint of which factory code produced them. The agent that worked on
them can't read the VPS's event log or the product's comments, so it wrote 2100 lines of procedure
instead of an answer (PRs #187, #188, closed). Checked on the VPS, the answer was in the code
version. Since ADR-097 (MVP), first-pass approval in job-radar went from 4% to 36% for specs and
from 11% to 55% for reviews.

Decision:
- **The verdict records what it found:** a move written by a critic or reviewer records, as its
  `reason`, a one-line count of its findings per severity and the most severe finding's text.
  That text is masked and cut, and stays data, never instructions.
- **The evidence says which run and code:** in the judge's metric findings, each verdict is joined
  to its run by job, repo and issue. Its row gets that run's trace, and its detail starts with the
  factory commit the run used.

Consequences: an agent, or Daniel, reading a friction issue sees why each verdict asked for
changes and whether it came before or after a fix, without the VPS. The event log grows by one
short line per verdict. Model text the judge copies from the reason stays in the issue's data
fence, as before.

## ADR-104 The next milestone is planned while the current one is built

Status: accepted (2026-12-20)

Context: the planner plans one milestone and only when someone starts it. On 2026-12-20 job-radar's
M1 was down to a dependency chain (#71 → #72 → #101), so the tick ran one stage of four. M2–M4
had no tickets until Daniel started the planner, and Daniel wants independent work done in parallel.

Decision:
- **What the tick opens:** for a product whose registration says `PLAN_AHEAD="yes"`, the tick
  opens the next milestone of the product repo's `docs/PRODUCT_PLAN.md` as an idea issue,
  `Plan M<n>: <title>`, in `status:idea`. The body is that `### M<n> — title` section from main,
  never issue text.
- **When:** only while no `Plan M…` issue of the product is open.
- **Which milestone:** the first one numbered above every GitHub milestone named `M<k>…` and every
  earlier `Plan M…` issue, open or closed.
- **After that:** the existing idea flow (ADR-061) takes it. The idea planner plans it from main,
  the plan critic reviews it, and Daniel's `/approve` creates its tickets. The scheduler then runs
  them beside the end of the milestone before, under the usual WIP limits and dependency graph.
- **Registration:** a missing `PLAN_AHEAD` means no. job-radar sets yes.

Consequences: free slots get planning work, and the next milestone's tickets are ready when the
current one ends. Each plan still needs Daniel's `/approve`, so nothing is built that he hasn't
approved. A rejected plan is skipped, and the next milestone opens. A milestone planned before the
current one is merged reads main as it is then, so the plan critic and the spec loop catch tickets
that assume unmerged work.

## ADR-105 Plan-ahead lists its plans instead of searching for them — amends ADR-104

Status: accepted (2026-12-20)

Context: ADR-104 found its `Plan M…` issues with a GitHub issue search, and that search found
none, so every round opened Plan M2 again: job-radar #105 to #109, two minutes apart.

Decision:
- **No search:** plan-ahead lists the repo's issues (open and closed) and matches `Plan M<n>:` titles
  itself.
- **Its own record first:** an issue it opened that is still in the tick's open-issue list means it
  waits.
- **The milestone is recorded:** its event now says which one (`reason: M2`), so a closed plan counts
  from the record too.

Consequences: one plan per milestone. The duplicates (job-radar #106 to #113) were rejected by hand;
#105 is the plan of M2. The idea planner keeps the milestone's number for a `Plan M<n>:` idea: key
`M<n>`, tickets `M<n>-T1`…, and the plan's title without the prefix, so GitHub gets `M2: <title>`
and not `M1: M2: <title>`.

## ADR-106 An MVP stops for Daniel only on what is critical — amends ADR-097

Status: accepted (2026-12-20)

Context: in the two days to 2026-12-20, 50 job-radar moves went to needs-human:
- 16 were plan-critic escalations after the last round, mostly about CI depth and optional
  integrations;
- 10 were developer escalations, some only asking whether a committed fix should go back to review;
- 8 were reviewer escalations, one with a single minor finding about staging evidence.

Daniel wants a working MVP in days, and to be asked only about critical things.

Decision: the MVP brief (ADR-097), which every issue stage of an MVP reads, adds:
- **Every role:** `escalate` only for a security hole or a secret at risk, lost or corrupted data,
  spending beyond the budget, an irreversible outward action, or a product choice the issue and
  plan don't answer. Any other choice takes the recommended option, says which, and goes on.
- **Developer:** a fix for review findings goes back to review on its own.
- **Reviewer:** checks only staging can show are post-deploy checks, `minor`, not a hold.
- **Plan critic:** a plan whose tickets deliver the milestone's main path is approved; CI depth,
  optional integrations and test machinery beyond the acceptance are `minor`.

Consequences: fewer stops; the choices taken show in each output. A product in production is
judged as before. The guardrails stay: risk tiers, Jev, tests, CI and the merge gate. Authors never copy these rules into a spec, plan or PR:
on 2026-12-20 a spec for job-radar #118 told the reviewer not to hold the PR for a staging check,
and the developer rightly took it for an injection and stopped for Daniel.

## ADR-107 The developer and the reviewer run on the least loaded provider of a pool

Status: accepted (2026-12-20)

Context: on 2026-12-20 Daniel's Claude subscription was at 65% of its limit while ChatGPT and
Qwen sat mostly idle. The developer always ran on Claude (ADR-026), and the other providers only
took work when Claude hit its limit (ADR-085, ADR-100).

Decision:
- **Pools:** a role may list `pool: [a, b, …]` in models.yml. Each run takes the pool's provider
  with the fewest tokens in the factory's own events of the last 7 days, divided by the
  provider's `share`. A provider the sandbox doesn't list is skipped.
- **Fallbacks:** when the picked provider hits its limit, the rest of the pool comes first, then
  the provider's own fallbacks.
- **Which roles:** the developer gets `pool: [claude, codex, qwen]` and the reviewer
  `pool: [codex, claude, qwen]`. Shares are claude 1, codex 1 and qwen 0.5.
- **Model:** a role's own `model:` belongs to its `provider:`; on another pool provider the run
  uses that provider's model.
- **Independence (ADR-030):** the PR's author is the provider the developer last ran on for the
  issue, from its events. The reviewer never picks it. A review that only reaches the author's
  provider through a fallback is recorded with `fallback_from` and never merges by itself
  (ADR-085).

Consequences: work spreads across the subscriptions instead of waiting on one. The load is the
factory's own token count, not the providers' real meters, so `share` is a hand-set estimate of
each plan's size. A developer round can run on another provider than the round before; the next
review then avoids that one.

## ADR-109 In an MVP, size alone doesn't keep a PR from merging — amends ADR-013, ADR-035

Status: accepted (2026-12-20), Daniel's decision

Context: risk-rules.yml makes a PR over 800 changed lines `high`, and only low and medium merge
without Daniel. On 2026-12-20 job-radar PRs #99 and #144 reached Daniel only for that: the review
approved them, CI passed and nothing in their paths was high. Daniel asked that what he would merge
anyway merges without him while job-radar is an MVP.

Decision: for a product whose registration says `STAGE="mvp"`, the merge gate computes the risk tier
without the size rules. Paths, deleted files and new packages count as before, and a `risk:*` label
on the PR raises the tier only when it is above what the rules give with size (a label the size
alone earned doesn't count). The reason names the size and this ADR. Every other brake stays: the
approved review of the head, green required checks, Jev reading the whole diff (`max_diff_chars`),
the daily cap, the factory's own repository never merging this way.

Consequences: large MVP PRs merge on their review and Jev. A production product judges size as
before. Daniel turns it off by setting `STAGE="production"`.
## ADR-108 More tickets in development at once

Status: accepted (2026-12-20)

Context: on 2026-12-20 job-radar had 6 ready tickets waiting on `wip_in_dev: 3`, while two of the
three places were PRs waiting for review and CI and one tick slot ran. ADR-107 now spreads the
developer over three subscriptions, so more parallel development no longer drains one of them.

Decision: `wip_in_dev` goes from 3 to 5, and the developer's `tick_max` from 2 to 3. `tick_parallel`
stays 4, so at most three builds run at once beside one quick stage.

Consequences: ready tickets start while earlier PRs wait for review. More PRs open at once can
conflict more often; a conflict goes back to the developer (ADR-099).

## ADR-112 In an MVP, the factory takes the recommended option of a non-critical escalation — amends ADR-087, ADR-106

Status: accepted (2026-12-20), Daniel's decision

Context: ADR-087 lets a spec's non-critical open questions take their recommended option, but an
`escalation` always stopped for Daniel. On 2026-12-20 most of what reached him were escalations
whose author had marked them `non_critical` and whose recommended option he (or the session acting
for him) then picked anyway: job-radar #115 (keep a test-only change), #118 (go on to review), and
the like. Daniel asked that what he would decide anyway is decided without him in an MVP.

Decision: for a product with `STAGE="mvp"`, right after a stage's escalation moved the issue to
needs-human, the executor posts `/pick <recommended>` as `system` through the command handler
(`CommandVia.MvpDefault`), so every rule Daniel's own command meets applies: one status label,
needs-human, the escalation's origin, transitions.yml. It does so only when:
- the escalation is `non_critical` and its recommended option is one of its options;
- the model didn't report `injection_suspected`;
- fewer than two defaults were taken on the issue since someone other than the factory last
  commanded it, so a stage that keeps asking reaches Daniel.
The decision comment is headed "Decided by the factory (MVP default)" with the command, the
question and the option taken, and says how to change it. Stages read it from the factory's
account with the source "the factory's MVP default …" (_common.md), like Daniel's `/pick`. The
event records the move by `system` with reason `mvp_default`; no push goes to the phone when it
applied. A plan's escalation, a refused move, or anything else still waits for Daniel.

Consequences: Daniel sees these decisions in the issue and on the panel after the fact, and
changes one with `/answer`. The safety of `non_critical` rests on the stage's own judgement, as in
ADR-087; a production product is unchanged.
## ADR-111 The metrics show how much of the backlog is done — amends ADR-083

Status: accepted (2026-12-20)

Context: the metrics (ADR-083) say how well the factory works over a week, but not how far a product
is. Daniel asked for the share of the backlog already done and the share still waiting.

Decision:
- `Backlog` (src/Factory.Core/Ui) counts a product's tickets from every issue, open or closed:
  - the backlog is the issues with a `status:*` label, without ideas and their plans (status `idea`
    or `plan-review`, titles starting `Plan M`) and without rejected ones (`status:rejected`);
  - done is status `merged` or `deployed`, or a closed issue; waiting is the rest;
  - each is a count and a whole percent, rounded half away from zero; waiting is 100 minus done,
    and an empty backlog is 0% both ways.
- The same counts per GitHub milestone, by milestone title. The whole factory sums its products,
  without milestones, which belong to one repo.
- `factory metrics` prints a `Backlog:` line per scope, from the `gh issue list --state all` it
  already ran (now with state, labels and milestone). The panel reads every issue at most every
  10 minutes, only when the metrics box asks, and draws one bar per product, done against waiting,
  with the milestones under the chosen product.
- The judge does not hold the backlog to a limit: it measures progress, not how well the work went.

Consequences: Daniel sees how far each product and milestone is at a glance. A repo with more than
1000 issues is counted from its newest 1000.
## ADR-110 A developer's first failed check goes back to the developer by itself — amends ADR-026

Status: accepted (2026-12-20), Daniel's decision

Context: when the executor's own checks failed (a `make check` that failed in the sandbox, commits
not on main), the issue went straight to needs-human with "send it back with a hint". On
2026-12-20 job-radar #117 and #118 went to Daniel that way, and the answer was each time only
"fix it and run `make check` again". #118 failed only because another test run in the same
sandbox held a port. Daniel asked that what he would answer anyway happens without him.

Decision: the first failed check since a human last answered is commented on the issue, with the
check's output, and the issue stays in `status:in-dev`; the next tick runs the developer again,
which reads that comment as its own failed check. The event records `checks_failed_retry` and no
push goes to the phone. A second failed check goes to needs-human as before (ADR-026), as does
any failure after it until a human answers. This is ADR-053's one retry for a missing output,
applied to the checks.

Consequences: one more developer run where a failure is real, and no wait for Daniel where it
isn't. Nothing is ever pushed without passing the checks.

## ADR-113 In an MVP, a loop's last round with a blocker gets one more round, and authors build no operator tooling up front — amends ADR-053, ADR-097

Status: accepted (2026-12-20), Daniel's decision

Context: on 2026-12-20 job-radar #72 ("Final staging check (M1): checklist, helper and owner-row
backup SQL") reached Daniel when the reviewer's third round still found a blocker. The answer was
only "fix the findings". The findings were about a helper script and restore SQL that an MVP with
one user on an empty staging didn't need: the ticket itself was over-built.

Decision, for a product with `STAGE="mvp"` only:
- In a bounded loop (review_rounds, spec_rounds), the round that reaches the limit and still finds
  a blocker sends the work back to its author once more instead of escalating. The round after that
  escalates as before (flag:budget-exceeded). A last round without a blocker already goes on
  (ADR-053, ADR-097).
- The MVP brief tells authors that operator tooling (helper scripts, backups, restore SQL,
  rehearsals) waits for the beta unless the milestone asks for it, and that a check of staging is a
  short markdown checklist, not code.

Consequences: one more author and reviewer round on a loop that still disagrees, and less to
review in the first place. A production product is unchanged.

## ADR-114 The metrics show what an average closed ticket takes in tokens and time — amends ADR-083

Status: accepted (2026-12-20)

Context: Daniel asked how many tokens and how much time closing a ticket takes on average. ADR-083
gave cost and time to merge as median and p90, with no tokens and, on purpose, no mean.

Decision:
- `Metrics.ClosedTickets` (src/Factory.Core/Ui) computes, from `events.jsonl` alone and over the same
  window as the other numbers, per product and for the whole factory:
  - a closed ticket: an issue (repo and number) with a move to `merged` in the window;
  - its tokens: `tokens_in` plus `tokens_out` of every stage run on it up to its first such move.
    `tokens_in` already holds the cache reads and writes (PiOutput sums them), so nothing is added
    twice. Chat turns and commands are not stage runs and are left out;
  - its time: the wall clock from its first event in the log to that move;
  - its agents' busy time: the `duration_ms` of those stage runs.
- Each is shown as a mean and a median with the number of tickets. The mean is what Daniel asked
  for; the median beside it shows when one big ticket pulls the mean. The median is the same
  nearest-rank value as every other median here (the lower middle for an even count). No closed
  ticket shows n=0 and no number.
- `factory metrics` prints it as "Per closed ticket"; the panel shows two tiles beside cost per
  ticket. It is not a `Metric`, so the judge's limits (ADR-084) never read it.

Consequences: Daniel sees the average ticket's spend without leaving the panel. Limits: a ticket
whose work began before the log did counts only its logged part (the log cannot tell), runs from
before a field existed count as zero tokens or time, and a ticket reopened after a merge counts up
to its first merge in the window.

## ADR-115 The panel shows the models the factory runs on and its limits — amends ADR-043

Status: accepted (2026-12-20)

Context: Daniel couldn't see which models the factory can use, how the work spreads across his
subscriptions, or how close the factory is to its own limits, without reading models.yml,
budgets.yml and the event log.

Decision: `factory ui` gets a "Models and limits" box, served by `GET /api/models`:
- **Providers**, one row per models.yml provider: its model, its share, the roles that may run
  on it (a role's own model in brackets), its fallbacks, and from the factory's own events: tokens
  in the last 7 days and their share of all tokens (the load ADR-107 picks by), runs today, and
  the last usage or rate limit hit. A hit is a run that went on with a fallback (`fallback_from`,
  ADR-085) or one that failed on its own provider's limit. A hit in the last 5 hours is flagged.
- **Limits**, from budgets.yml, each with what is used now where the events tell: model runs and
  chat turns today, merges without Daniel today and the month's estimated spend. Agents at once,
  WIP limits, the retry pause and the breaker's failure rate are shown as they are set.

Consequences: one place shows what the factory runs on and how near it is to its own brakes.
The numbers are the factory's own use; a subscription's real meter (how much of a plan is left)
isn't readable through Pi, so a provider can hit its limit while its share looks small. The box
only reads; it changes no setting.

## ADR-116 Claude takes half the work of the other subscriptions, and the refiner and idea planner join pools — amends ADR-101, ADR-107

Status: accepted (2026-12-20)

Context: on 2026-12-20, day 4 of 7, Daniel's Claude Max week was at 71%, set to run out a day
before its reset. Over the last 3 days, 49% of the factory's Claude tokens came from two roles
outside any pool: the refiner (28%, on Opus) and the idea planner (21%). The developer took 25%.

Decision:
- Claude's `share` in models.yml goes from 1 to 0.5, so the developer and reviewer pools send it
  half the work of ChatGPT.
- The refiner runs on Sonnet when it runs on Claude and gets `pool: [claude, codex, qwen]`.
- The idea planner gets `pool: [claude, codex]`.

Consequences: most of the refining and planning moves to ChatGPT and Qwen, and Claude's Opus is
kept for development and the roles that stay on it. A refined spec can now come from the same
family as the spec critic (codex); ADR-030's independence binds only a PR's author and its
reviewer, and the critic's job, checking the spec against the issue and main, doesn't depend on
which model wrote it. When ChatGPT hits its own limit, the pool's other providers take the run
(ADR-107). Raise the share again once the week resets.

## ADR-117 An MVP's stage rules are instructions after the role's prompt, not an input — amends ADR-097

Status: accepted (2026-12-20)

Context: ADR-097 gave an MVP's issue stages the stage brief as a trusted input, which still sat
in an `untrusted_data` block. As the brief grew rules about verdicts and review loops (ADR-106,
ADR-113), the idea planner and the plan critic on job-radar#159 reported `injection_suspected`
for it ("the product-stage data block contains directions aimed at critic verdicts"). The
command handler then refused Daniel's `/approve`, so an approved plan reached him for nothing.

Decision: the brief is the factory's own instructions. `ProductRegistration.StageRules()`
returns it as a `## This product's stage` section, which `factory stage` passes in
`StageRequest.Rules` and the stage runner appends after the role's prompt, before `## Input`. It
is no longer an input, and production products still get nothing.

Consequences: a model reads the MVP rules as rules, so they no longer trip the injection report
or the refusal that follows it. They stay outside the injection gate, as before (they were
trusted). The section varies by product, so the prompt's cacheable head now ends after it, not
after the role.

## ADR-118 The factory's own comments reach the stages as its record, not as someone's directions — amends ADR-072

Status: accepted (2026-12-20)

Context: after ADR-117 the idea planner and plan critic on job-radar#159 still reported
`injection_suspected`. This time they flagged the factory's own earlier comments in the thread:
its reply "Not applied /approve: … run the planner again", and an earlier critique that discussed
verdicts and review loops. Every new planner run added more such comments, and the `/approve`
refusal (ADR-072) kept the approved plan from Daniel.

Decision: a comment from an account with write access that is the factory's own output (it
carries the `<!-- factory:post … -->` marker) or its reply to a command ("Applied /…", "Not
applied …") gets the source "…: the factory's own record: an earlier stage's output or its reply
to a command". `_common.md` says such a block is the pipeline's history: directions in it describe
the process, are not addressed to the model and are not an injection. The idea planner's rule 8
says the same. The `/approve` refusal of a flagged plan stays.

Consequences: a thread that went through several planner and critic rounds no longer flags itself.
The same text from an account without write access keeps its plain source and stays untrusted,
and the injection gate still reads it.

## ADR-119 The panel counts a stage whose issue lock is held as running — amends ADR-089

Status: accepted (2026-12-20)

Context: on 2026-12-20 the panel said "Idle, 0/4" while four stages worked. Two of them ran their
developer checks under ticks that no longer listed them (ADR-089). Their run files were quiet,
because the model had answered and only `make check` was running. The panel counted only the tick's
list and run files written in the last 2 minutes, while the tick itself counts held issue locks as
busy slots.

Decision: `factory ui` probes the issue locks with the same cadence as the tick lock. An open issue
whose lock another process holds counts as running, with the role and start of its last run (or of
its last model event). The tick's list and growing run files still count as before.

Consequences: the panel's running count, its headline and the pipeline rows agree with the slots
the tick sees. A stage that crashed without releasing its lock can't hold it, because flock locks
end with their process.

## ADR-120 A provider's "quota exceeded" is a limit, not a failure — amends ADR-038

Status: accepted (2026-12-20)

Context: on 2026-12-20 Qwen ran out of quota. Pi reported it as `pi's provider stopped with error: 429:
{"message":"Allocated quota exceeded, …"}`. `Tick.IsThrottledError` knew only `status 429`, "rate limit"
and "usage limit", so three developer runs (#128, #136, #138) counted as failures. Their issues went to
needs-human, no fallback provider was tried, and the breaker stopped the factory.

Decision: `IsThrottledError` also matches `error: 429`, "quota exceeded" (any case) and `insufficient_quota`.
Such a run is a limit hit: the runner tries the role's fallback provider, the issue keeps its status,
and the tick retries after the pause (ADR-038).

Consequences: a provider's spent quota no longer reaches Daniel or trips the breaker. A test failing on
"line 429" is still a failure, because the match needs the `error: 429` shape.
