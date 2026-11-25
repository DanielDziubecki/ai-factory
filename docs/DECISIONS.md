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
*Superseded in part:* the harness and isolation of headless runs by ADR-010; where agents run
by ADR-011. Deploy credentials stay out of agent stages, unchanged.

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
  stage executor is built (Phase 2) and recorded here.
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
Consequences: the sandbox shares the VPS's kernel, so a VM would be stronger. `dev` is in
`incus-admin`, which equals root on the VPS. Incus 6.0 applies ACLs per network, so all
sandboxes share one policy and the allowlist is the union of all products' additions.
Docker on the VPS itself can be switched off once everything runs in sandboxes. GitHub must
stay reachable, so data could still leave through it; least-privilege tokens per stage
(ADR-005) and review reduce that.

---

## Open decisions (resolve in the phase noted)

| # | Question | Default proposal | Phase |
| --- | --- | --- | --- |
| O-1 | Headless auth and billing for Claude | **Resolved by ADR-010:** Pi on the Claude and ChatGPT subscriptions | 0 |
| O-2 | Exact headless flags of installed Codex version | **Resolved by ADR-010:** stages use Pi; its flags are recorded when the stage executor is built | 0 |
| O-3 | Docker: rootless vs `docker` group for `factory` user | **Resolved by ADR-011:** an Incus sandbox per product, with its own Docker inside | 0 |
| O-4 | Monthly token budget | Set in `budgets.yml`, alert at 80% | 0 |
| O-5 | Locus for develop/review vs direct agent CLI calls | Locus for develop+iterate, direct CLI for refine/critique/review | 3 |
| O-6 | Notification channel | ntfy (self-hosted or ntfy.sh with private topic) | 2 |
| O-7 | Deploy target for products | Docker Compose on a separate VPS or the same VPS behind Caddy | 4 |
| O-8 | Langfuse self-hosted vs cloud | Cloud free tier first (self-host needs Postgres + ClickHouse) | 4 |
| O-9 | Error tracking | GlitchTip self-hosted (Sentry-compatible SDKs) | 5 |
| O-10 | GitHub App vs fine-grained PATs for the factory identity | GitHub App (per-repo, short-lived tokens, distinct bot actor). A token other than `GITHUB_TOKEN` is required anyway: `GITHUB_TOKEN` label changes do not trigger workflows | 2 |
