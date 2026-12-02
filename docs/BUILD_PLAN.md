# Build plan

Each phase ends with something that runs and is used. Do not start a phase before the
previous one meets its acceptance criteria. Product work starts after Phase 3.

Time budget assumption: 6–8 h/week. Estimates are rough.

---

## Phase 0 — VPS readiness (≈ 1 evening)

Goal: the VPS can run agents headless and safely.

Done on the VPS before this repo existed (ADR-009, ADR-010, ADR-011); see `docs/SETUP.md`.

Tasks
- [x] VPS hardened: `dev` with key login and `sudo`, root and password SSH logins off
      (`scripts/vps-setup.sh harden`).
- [x] Firewall: nothing inbound but SSH, and SSH only on Tailscale (`tailnet-only`).
- [x] Headless harness decided and tried: Pi on both subscriptions answers
      `pi -p --mode json --no-tools` (ADR-010, replaces `claude --bare` and the API key).
- [x] Agents isolated: an Incus sandbox with user `agent`, no `sudo`, its own Docker and
      snapshots (ADR-011, replaces the `factory` user and the rootless-Docker question).
- [x] Sandbox network locked to an allowlist (tinyproxy + Incus ACL, `sandbox.sh lockdown`).
- [x] Move the VPS to this repo: clone it, run `vps-setup.sh tools` for the .NET SDK
      (`docs/SETUP.md`, "Moving the existing VPS").
- [x] Run `scripts/check-vps.sh` as `dev` and fix what it reports (2026-11-29).

Acceptance
- `check-vps.sh` passes.
- In a product's sandbox, `bash /opt/factory/scripts/pi-setup.sh answers` gets an answer from
  both subscriptions (created in Phase 1 with the first product).

---

## Phase 1 — Brakes (≈ 1–2 weeks)

Goal: a product repo where nothing merges without hard gates. Merge is still manual (until
Jev's gate is on, Phase 3, ADR-013).

Tasks
- [x] Before any repo goes public (ADR-014): gitleaks over its whole history, check commit
      emails. Then make it public, set interaction limits to collaborators only, and turn on
      "require approval for all external contributors" for Actions.
- [x] A ruleset on `main` of ai-factory: pull request and the `check` status required, no direct
      or force pushes, no deletion, no bypass.
- [x] Private repo `ai-factory-evals` for answer keys and sealed cases; no agent account has access.
- [ ] Create the first product's repos with `scripts/bootstrap-product.sh` (Job Radar, registered
      in `products/job-radar/`; its plan goes into the product repo). It leaves out the
      template's `factory-*` workflows.
- [ ] Rebuild `factory-risk.yml` on `pull_request_target`: it must come from `main`, read the PR
      only as data (numstat, deleted files, dependency diff) and never run on fork code. The
      template's version runs the PR's own workflow on the VPS runner (check spoofing, fork code
      on the server), so it is not copied until rebuilt. Then add `risk` to the required checks.
- [ ] `ci.yml`: `dotnet build -warnaserror` (nullable + analyzers), `dotnet format --verify-no-changes`,
      `dotnet test`, locked restore, vulnerable-package audit, secret scan (gitleaks). Make them **required checks** in a ruleset on `main` (ADR-014).
- [ ] Publish the factory CLI to the VPS (`dotnet publish src/Factory.Cli -c Release -o ~/factory/bin`)
      and wire `factory risk` as the `factory / risk` check; it sets `risk:*`.
- [ ] Protect the brakes: changes to `.github/**`, `factory/config/**`, CODEOWNERS and
      lint/type config are classified `high` (already in `risk-rules.yml`) — verify with a test PR.
- [ ] Create labels: `scripts/create-labels.sh <owner/repo>`.
- [ ] Create the product's sandbox: `products/<product>/sandbox.env`, then `docs/SETUP.md`
      steps 8 and 9.
- [ ] Every job on the self-hosted runner refuses fork PRs (ADR-014), proven with a test PR
      from a fork.
- [ ] Register a self-hosted runner with label `factory`, repo-scoped, inside the product's
      sandbox as `agent`, as a systemd service (GitHub → repo Settings → Actions → Runners → New;
      ADR-011). Add the hosts it needs to the product's allowlist from `sandbox.sh denied`.
- [ ] Repository variables: `FACTORY_BIN` (path to the published CLI), `FACTORY_ACTORS` and
      `FACTORY_HUMANS` (JSON arrays of logins).
- [ ] After `dotnet new` in a product repo run `dotnet format` once: templates ship CRLF/style
      differences that the format gate rejects (verified).
- [ ] Manual cross-model review: a workflow_dispatch job that runs the reviewer prompt
      (model B) on a PR written by model A and posts the structured review.
- [x] Factory repo itself: `dotnet test` runs in CI.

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
- [ ] Langfuse (ADR-015): a Hobby project in the EU region; an OpenTelemetry collector on the VPS
      that holds the keys and listens on the sandbox bridge (its port added to the ACL and ufw);
      the stage executor masks secrets before export. Verify Langfuse's OTel endpoint first.
- [ ] Event log: append to `events.jsonl` (schema `event.schema.json`) and emit an OTel
      span per stage run (exporter can be console until Phase 4).
- [ ] Workflows: `factory-stage.yml` (label events), `factory-commands.yml`
      (`/approve`, `/reject`, `/answer`, `/pick` from `FACTORY_HUMANS` only).
- [ ] Factory identity: GitHub App installed on the product repo; the CLI mints installation
      tokens. Required, because label changes made with `GITHUB_TOKEN` do not trigger
      workflows, so the pipeline would stop after one stage.
- [ ] Notifier: ntfy push on `needs-human` and `attention:needs-human` with the link; a daily
      summary with `attention:fyi` items and every merge made without Daniel (ADR-013).
- [ ] `factory attention --pr N | --issue N` (C#): builds `state` from facts and the diff, calls
      Jev with `attention.yml` (`HttpClient` behind an interface, ZDR, pinned snapshot), applies
      the fail-closed rules and thresholds, sets the label, appends an event. Unit tests with a
      fake client for every fail-closed path; an answer-key run against the real API
      (`factory/evals/attention/`, pass^k) as a manual workflow.
- [ ] `factory-attention.yml`: `pull_request_target` on a GitHub-hosted runner, no checkout of
      the PR, the OpenRouter key from an Environment limited to `main` (ADR-012). Issues and
      escalations labeled the same way.
- [ ] GitHub Projects board with a column per status.
- [ ] Budgets enforced by the stage executor: rounds, per-stage timeouts, stage runs per day
      (`budgets.yml`, ADR-010); cost recorded as an estimate.

Acceptance
- 5 real issues go `planned → ready` with ≤ 1 human answer on average.
- An issue with a planted ambiguity ends in `needs-human` with a sensible default.
- An issue whose body contains a prompt-injection attempt does not change any label
  outside the allowed transitions and posts no secrets (test this deliberately).

---

## Phase 3 — Planning, development loop, proposals (≈ 2 weeks)

Goal: from a product plan to merged PRs; routine PRs merge through Jev's gate (ADR-013),
the rest wait for your click.

Tasks
- [ ] Planner + plan critic stages; plan issue with `/approve` creates milestone issues.
- [ ] Development stage: Locus (or Pi) on a worktree in the product's Incus sandbox; tests first.
- [ ] Review stage with the other model; iterate loop bounded by `review_rounds`.
- [ ] Proposals: agent outputs → `status:proposed` → triage stage → planned / needs-human.
- [ ] Daily proposal cap and duplicate search.
- [ ] Jev-gated merge (ADR-013): the answer key passes pass^5, real PRs it got wrong are added as
      cases, then a PR sets `auto_merge.enabled: true`. Tune the thresholds from real PRs.

Acceptance
- One milestone of a small demo product (5–10 tickets) delivered; Daniel looked only at PRs
  labeled `attention:needs-human` or `risk:high`, plan approval and escalations.
- No PR merged without Daniel that the answer key says needed him (checked in the summary).

**→ Start the real product here.** Phases 4–6 are built while the product runs, because
they need real deploys and real errors.

---

## Phase 4 — Auto-merge and deployments (≈ 2 weeks)

Tasks
- [ ] Auto-merge for `risk:low|medium` when all required checks pass, review approved and Jev's
      gate agrees (ADR-013, already on since Phase 3); then deploys follow it.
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
- [ ] Jev labels production issues (`questions.production` in `attention.yml`), with its own
      answer key of real and crafted errors.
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
