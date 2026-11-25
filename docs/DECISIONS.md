# Decisions

Format: short ADRs. Status is `accepted`, `proposed` or `open`.
Add new decisions at the bottom; never rewrite an accepted one, supersede it.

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

## ADR-006 Append-only event log — accepted
Every stage run appends an event (`factory/schemas/event.schema.json`) and emits an
OTel span. Comments on issues are the human-readable mirror, not the source of truth.

## ADR-007 Visibility tools — accepted
GitHub Projects (what is happening), Grafana (health/cost), Langfuse (LLM detail),
herdr (live agent terminals). No custom UI until these prove insufficient.

## ADR-008 .NET for the factory and products — accepted
The factory CLI and the products are C#/.NET 10. One language to master while learning AI
engineering; strong typing and analyzers act as additional brakes for agent-written code.
Prompts and schemas stay language-neutral.

---

## Open decisions (resolve in the phase noted)

| # | Question | Default proposal | Phase |
| --- | --- | --- | --- |
| O-1 | Headless auth and billing for Claude | API key with monthly cap; `--max-budget-usd` per stage | 0 |
| O-2 | Exact headless flags of installed Codex version | Record after `codex exec --help` | 0 |
| O-3 | Docker: rootless vs `docker` group for `factory` user | Rootless if VPS supports it | 0 |
| O-4 | Monthly token budget | Set in `budgets.yml`, alert at 80% | 0 |
| O-5 | Locus for develop/review vs direct agent CLI calls | Locus for develop+iterate, direct CLI for refine/critique/review | 3 |
| O-6 | Notification channel | ntfy (self-hosted or ntfy.sh with private topic) | 2 |
| O-7 | Deploy target for products | Docker Compose on a separate VPS or the same VPS behind Caddy | 4 |
| O-8 | Langfuse self-hosted vs cloud | Cloud free tier first (self-host needs Postgres + ClickHouse) | 4 |
| O-9 | Error tracking | GlitchTip self-hosted (Sentry-compatible SDKs) | 5 |
| O-10 | GitHub App vs fine-grained PATs for the factory identity | GitHub App (per-repo, short-lived tokens, distinct bot actor). A token other than `GITHUB_TOKEN` is required anyway: `GITHUB_TOKEN` label changes do not trigger workflows | 2 |
