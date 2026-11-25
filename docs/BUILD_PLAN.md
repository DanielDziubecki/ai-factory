# Build plan

Each phase ends with something that runs and is used. Do not start a phase before the
previous one meets its acceptance criteria. Product work starts after Phase 3.

Time budget assumption: 6–8 h/week. Estimates are rough.

---

## Phase 0 — VPS readiness (≈ 1 evening)

Goal: the VPS can run agents headless and safely.

Tasks
- [ ] Run `scripts/check-vps.sh` on the VPS (`ssh oncall-seat-dev`) and fix what it reports.
- [ ] Create a dedicated non-root user `factory`; the runner and agents run as this user.
- [ ] Docker works for `factory` (rootless or `docker` group, decide in DECISIONS.md).
- [ ] Verify agent CLIs headless:
      `claude --bare -p "say ok" --output-format json` returns JSON with `result`
      and `total_cost_usd`; `codex exec` equivalent works. Record exact flags of the
      installed versions in `docs/DECISIONS.md` (they change often).
- [ ] Decide auth for headless runs. Note: `--bare` mode does not use subscription
      login; it needs `ANTHROPIC_API_KEY` (or an `apiKeyHelper`). Decide budget.
- [ ] Firewall: only SSH (and Tailscale) inbound. Nothing else exposed publicly.

Acceptance
- `check-vps.sh` passes.
- A headless call from user `factory` returns structured JSON from both model families.

---

## Phase 1 — Brakes (≈ 1–2 weeks)

Goal: a product repo where nothing merges without hard gates. Merge is still manual.

Tasks
- [ ] Create a private sandbox product repo from `templates/product-repo/`.
- [ ] `ci.yml`: `dotnet build -warnaserror` (nullable + analyzers), `dotnet format --verify-no-changes`,
      `dotnet test`, locked restore, vulnerable-package audit, secret scan (gitleaks). Make them **required checks** via branch protection on `main`.
- [ ] Publish the factory CLI to the VPS (`dotnet publish src/Factory.Cli -c Release -o ~/factory/bin`)
      and wire `factory risk` as the `factory / risk` check; it sets `risk:*`.
- [ ] Protect the brakes: changes to `.github/**`, `factory/config/**`, CODEOWNERS and
      lint/type config are classified `high` (already in `risk-rules.yml`) — verify with a test PR.
- [ ] Create labels: `scripts/create-labels.sh <owner/repo>`.
- [ ] Register a self-hosted runner on the VPS with label `factory`, repo-scoped, running as
      user `factory` as a systemd service (GitHub → repo Settings → Actions → Runners → New).
- [ ] Repository variables: `FACTORY_BIN` (path to the published CLI), `FACTORY_ACTORS` and
      `FACTORY_HUMANS` (JSON arrays of logins).
- [ ] After `dotnet new` in a product repo run `dotnet format` once: templates ship CRLF/style
      differences that the format gate rejects (verified).
- [ ] Manual cross-model review: a workflow_dispatch job that runs the reviewer prompt
      (model B) on a PR written by model A and posts the structured review.
- [ ] Factory repo itself: `dotnet test` runs in CI.

Acceptance
- A PR that breaks a test, a type, or adds a fake secret cannot be merged.
- A PR touching `.github/workflows/` gets `risk:high` automatically.
- A cross-model review comment appears on a PR on demand.

---

## Phase 2 — Stage executor, refinement, critique, escalations (≈ 2 weeks)

Goal: a raw issue becomes an approved spec without you, or asks you one good question.

Tasks
- [ ] Extend the `factory` CLI (C#): `factory stage <name> --issue N`. Use `System.CommandLine`
      or keep the minimal parser; JSON Schema validation with `JsonSchema.Net`; GitHub via `gh` CLI
      or Octokit. Note: inline the `$ref` to `escalation.schema.json` before passing a schema to
      `claude --json-schema` (the CLI needs a self-contained schema).
      Generic runner driven by `transitions.yml`, `models.yml`, prompt file and schema.
- [ ] Untrusted-content wrapper: every fetched text goes into a delimited data block.
- [ ] Output validation with JSON Schema; one retry; otherwise `needs-human`.
- [ ] Transition validator: reject label moves not in `transitions.yml`.
- [ ] Event log: append to `events.jsonl` (schema `event.schema.json`) and emit an OTel
      span per stage run (exporter can be console until Phase 4).
- [ ] Workflows: `factory-stage.yml` (label events), `factory-commands.yml`
      (`/approve`, `/reject`, `/answer`, `/pick` from `FACTORY_HUMANS` only).
- [ ] Factory identity: GitHub App installed on the product repo; the CLI mints installation
      tokens. Required, because label changes made with `GITHUB_TOKEN` do not trigger
      workflows, so the pipeline would stop after one stage.
- [ ] Notifier: ntfy push on `needs-human` with the issue link.
- [ ] GitHub Projects board with a column per status.
- [ ] Budgets enforced: spec rounds, tokens/cost per stage (`--max-budget-usd`).

Acceptance
- 5 real issues go `planned → ready` with ≤ 1 human answer on average.
- An issue with a planted ambiguity ends in `needs-human` with a sensible default.
- An issue whose body contains a prompt-injection attempt does not change any label
  outside the allowed transitions and posts no secrets (test this deliberately).

---

## Phase 3 — Planning, development loop, proposals (≈ 2 weeks)

Goal: from a product plan to merged PRs, with merge still requiring your click.

Tasks
- [ ] Planner + plan critic stages; plan issue with `/approve` creates milestone issues.
- [ ] Development stage: Locus (or agent CLI) in Docker sandbox on a worktree; tests first.
- [ ] Review stage with the other model; iterate loop bounded by `review_rounds`.
- [ ] Proposals: agent outputs → `status:proposed` → triage stage → planned / needs-human.
- [ ] Daily proposal cap and duplicate search.

Acceptance
- One milestone of a small demo product (5–10 tickets) delivered with merges as the
  only human action besides plan approval and escalations.

**→ Start the real product here.** Phases 4–6 are built while the product runs, because
they need real deploys and real errors.

---

## Phase 4 — Auto-merge and deployments (≈ 2 weeks)

Tasks
- [ ] Auto-merge for `risk:low|medium` when all required checks pass and review approved.
- [ ] Deploy target decided (see DECISIONS.md open items). Staging + production.
- [ ] Smoke tests after staging deploy; promotion to production.
- [ ] Medium risk: canary or feature flag; automatic rollback on SLO breach.
- [ ] High risk: `/approve` required, never defaults.
- [ ] Observability stack up (Grafana LGTM + Langfuse); events and spans exported.

Acceptance
- A low-risk change goes from `ready` to production with no human action.
- A deliberately broken deploy rolls back automatically and opens a bug.

---

## Phase 5 — Production intake (≈ 1–2 weeks)

Tasks
- [ ] Error tracking (GlitchTip self-hosted or Sentry) with OTel trace IDs.
- [ ] Intake: new fingerprint → `source:production` issue with evidence, rate limited.
- [ ] Circuit breaker on reopened fingerprints.
- [ ] Triage prompt treats all production text as untrusted (test with a crafted error
      message containing instructions).

Acceptance
- An injected production bug is detected, fixed, deployed and verified closed without
  human action, and its full journey is visible as one trace.

---

## Phase 6 — Factory observability and tuning (ongoing)

- [ ] Grafana "Factory" dashboard (see OBSERVABILITY.md).
- [ ] Weekly report issue: throughput, cost, escalations, rollbacks, top failure causes.
- [ ] Eval set for factory prompts: replay past tickets against new prompt/model versions
      before switching (regression check for the factory itself).
