# Build plan

Each phase ends with something that runs and is used. Do not start a phase before the
previous one meets its acceptance criteria. Product work starts with Phase 2: the engine is
built on the first product (ADR-017). The factory stays generic: nothing in it may depend on
one product.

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
Jev's gate is on, Phase 2 step 4, ADR-013).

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
- [ ] Register a self-hosted runner with label `factory`, repo-scoped, on the VPS as the
      factory's user (`dev`), outside every sandbox (ADR-017 supersedes "inside the sandbox as
      `agent`"), as a systemd service: `scripts/setup-runner.sh <product>` (docs/SETUP.md §13).
- [ ] Repository variables: `FACTORY_HUMANS` and `FACTORY_ACTORS` (JSON arrays of logins);
      `FACTORY_ROOT` only if ai-factory isn't at `~/src/ai-factory` on the VPS, `FACTORY_PRODUCT`
      only if the product's name isn't the repo's.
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

## Phase 2 — The engine, built on the first product (≈ 4–6 weeks)

Goal: from a product plan to merged PRs, with the factory moving tickets itself, asking Daniel
only through notifications, and every run visible in Langfuse. Built in five steps (ADR-017);
each step ends in real work on the first product (Job Radar), and each makes the next one
observable.

### Step 1 — Stage executor, events, Langfuse: the planner's first job
- [ ] `factory stage <role> --product <name> [--issue N]` (C#), on the VPS, outside every
      sandbox (ADR-017). Generic: driven by `models.yml`, the role's prompt and schema,
      `budgets.yml` and the product's registration; a test fails if a product name is in `src/`.
- [ ] Untrusted-content wrapper: every fetched text (plan, issue, comments) goes into a data
      block with a random boundary.
- [ ] Model work inside the product's sandbox: `pi -p --mode json` with the role's provider and
      model, the flags that load nothing implicitly (verified against `pi --help`, ADR-010),
      and the stage's timeout.
- [ ] Output validation with JSON Schema; one retry; otherwise `needs-human`. Every output
      schema has an escalation path, as `_common.md` promises.
- [ ] Event log: append to `events.jsonl` (schema `event.schema.json`) on the VPS, outside the
      sandbox.
- [ ] Langfuse (ADR-015): a Hobby project in the EU region; the executor exports one trace per
      stage run (OTLP over HTTP), with the keys in a file only the factory's user can read;
      secrets masked before export.
- [ ] First job: the planner reads Job Radar's `docs/PRODUCT_PLAN.md` and posts its milestone
      proposal for Daniel.
- Acceptance: the planner's run is one trace in Langfuse and one line in `events.jsonl`; a plan
  with a planted prompt injection sets `injection_suspected` and changes nothing else.

### Step 2 — Questions reach Daniel's phone
- [x] `factory diagnose --trace <id> | --last` (C#, ADR-020): one run's event and its Langfuse
      observations (`/api/public/v2/observations`, Viewer key), masked and capped; the model's
      answer stays in a fence it cannot close. Unit tests with a fake Langfuse client, including
      a trace whose content tries to instruct the reader. The issue thread (`--issue N`) comes
      with the factory's GitHub identity in Step 3.
- [x] Notifier (ADR-021): ntfy push on `needs-human`, on an escalation (with the issue link) and
      when the daily limit stops a run, each with the run's diagnosis; `factory summary
      --notify` once a day from cron.
- [x] Budgets enforced: per-stage timeouts and output retries (Step 1), stage runs per day
      (`rate_limits.stage_runs_per_day`). Rounds between stages (`loops.*`) need the stage
      loop, so they come with Step 3.
- Moved to Step 3: `/answer`, `/approve`, `/reject` from `FACTORY_HUMANS` only. They run in
  `factory-commands.yml`, which needs the factory's own GitHub identity (ADR-022). Until then Daniel answers by
  commenting and re-running the stage by hand.
- Acceptance: an issue with a planted ambiguity ends in `needs-human`, Daniel gets a push and
  answers with one comment; a stage that fails on purpose (an invalid model name) reaches him
  with a diagnosis that names the cause.
- **Done 2026-12-06** (verified on the VPS): a planner run with an invalid model ended in
  `needs_human`, the push reached the phone with the cause and trace id, and `diagnose --last`
  showed the event with its Langfuse observations. Answering by comment moves to Step 3 with the
  commands.

### Step 3 — The pipeline moves itself
- [x] Factory identity (ADR-022): the agent account's classic token, executor only
      (`scripts/setup-github.sh`); sandboxes without a GitHub login. A GitHub App from the second
      product. Required, because label changes made with `GITHUB_TOKEN` do
      not trigger workflows.
- [x] Workflows from `main` only, never from a fork (ADR-014): `factory-commands.yml` (comments) and
      `factory-tick.yml` (every 15 minutes, `factory tick --apply`: scheduler, then refiner and
      spec critic on the issues waiting for them; ADR-023 replaces the label-event
      `factory-stage.yml`).
- [x] Commands `/answer`, `/approve`, `/reject`, `/pick` from `FACTORY_HUMANS` only (moved from
      Step 2): `factory command`, with escalations logging their origin (`from_status`), called
      by the product template's `factory-commands.yml`. Running it needs the `factory` runner
      and the variables above, and Job Radar's repo needs the workflow by its own PR.
- [x] `/approve` on a plan issue creates its milestone and tickets, from the plan the executor
      recorded when it posted it (src/Factory.Core/Plans); a stopped approval continues. The tick
      puts them on the board (ADR-033).
- [x] Rounds between stages enforced: a `transitions.yml` row names its `bound` (a `budgets.yml`
      loop), counted in the event log since a human answered; the last round escalates with
      `flag:budget-exceeded` (refine ↔ critique now; review when it exists).
- [ ] `factory diagnose --issue N` with the issue's thread.
- [x] Transition validator: reject label moves not in `transitions.yml` (`factory transition`,
      src/Factory.Core/Transitions); needs-human exits only back to the escalation's origin.
      Callers (the workflows and commands below) still have to use it.
- [x] Scheduler: `factory schedule --product P --apply` moves planned tickets to `refining` in plan
      order, dependencies merged, within `wip_refining` (`factory tick` calls it).
- [ ] Stages: refine (`factory stage refiner --issue N --post`, from `refining`, with its
      milestone's tickets as context; it reads no code until Pi's tool flag is verified) and spec
      critique (`factory stage spec_critic --issue N --post`, from `critique`, its verdict moves the
      issue, bounded by `spec_rounds`), both run by `factory tick`; plan critic; development (Pi on a worktree in the
      product's sandbox, tests first); review with the other model, bounded by `review_rounds`.
- [x] Injection gate (ADR-024): Jev reads every issue stage's input before the model does; only a
      clear no lets it run (`scripts/setup-jev.sh`, `factory jev-eval`). Plan stages are not gated yet.
- [x] Development, first round (ADR-026): the scheduler moves `ready → in-dev` within `wip_in_dev`;
      `factory stage developer --issue N --post` runs Pi with tools in a worktree in the sandbox; the
      executor checks the commits, pushes the branch and opens the PR. A reviewer's later rounds and the
      tick for development and review come with the review stage.
- [x] Review (ADR-030): `factory stage reviewer --issue N --post` reviews the factory's PR with the
      other model, read-only in a worktree at its head, on two axes (spec, standards); `changes` sends
      it back to development, bounded by `review_rounds`; an approval waits for Daniel's merge.
- [x] The tick runs development and review (ADR-032): `tick_max: 1` for the developer, run after
      the quick stages; an approved review waits for the merge; a merged factory PR moves its issue
      to `merged`, so the scheduler starts what depended on it.
- [x] Skills per role (ADR-028): `skills:` and `when: {label: …}` in `models.yml`, checked at load;
      `factory/skills/` adapted and pinned (source, commit, MIT). Refiner `to-spec`; developer `tdd`,
      `prove-it-works`, `test-behavior-not-implementation`, and `diagnosing-bugs` on `type:bug`.
- [ ] Reviewer `code-review` skill (ADR-030 built the stage without it); planner `to-tickets` after
      an A/B run against job-radar#3's plan.
- [ ] Proposals: agent outputs → `status:proposed` → triage → planned / needs-human; daily cap.
- [x] GitHub Projects board with a column per status (ADR-033): the tick mirrors the labels on it.
- Acceptance: one Job Radar milestone (5–10 tickets) delivered with merges, plan approval and
  escalations as Daniel's only actions; an injected issue changes no label outside the allowed
  transitions and posts no secrets.

### Step 4 — Jev decides what needs Daniel
- [ ] `factory attention --pr N | --issue N` (C#): builds `state` from facts and the diff, calls
      Jev with `attention.yml` (`HttpClient` behind an interface, ZDR, pinned snapshot), applies
      the fail-closed rules and thresholds, sets the label, appends an event. Unit tests with a
      fake client for every fail-closed path; an answer-key run against the real API
      (private `<product>-evals`, pass^k) as a manual workflow.
- [ ] `factory-attention.yml`: `pull_request_target` on a GitHub-hosted runner, no checkout of
      the PR, the OpenRouter key from an Environment limited to `main` (ADR-012).
- [ ] Notifications only for `attention:needs-human`; `attention:fyi` in the daily summary.
- [x] Jev's merge gate (ADR-013, ADR-035): the tick's last step, `factory merge-gate`. Approved at
      the head and green → `ready-to-merge`; every deterministic brake, then Jev's `no_attention`
      → `gh pr merge --match-head-commit` as the agent account; anything else waits for Daniel in
      `ready-to-merge` with `attention:needs-human` and a push. Per product, off by default
      (`auto_merge.enabled` and `auto_merge.products`). The answer key is PR facts turned into the
      gate's own state; `factory jev-eval --pr` runs it pass^k.
- [ ] Switch it on for a product: `factory jev-eval --pr` passes pass^5 against the real API (and
      the private cases with `--cases`), real PRs it got wrong are added as cases, then a PR sets
      `auto_merge.enabled: true` and lists the product.
- Acceptance: no PR merged without Daniel that the answer key says needed him.

### Step 5 — The factory learns from its own logs (ADR-057)
- [x] `factory judge`, code not a model, reads `events.jsonl` daily and files recurring friction
      (failures by cause, escalations, loops that run out, breaker trips, cost outliers, stuck
      issues, gate refusals) as one `friction` issue per fingerprint in ai-factory, capped per day.
- [x] A `factory-ops` role reads a friction issue's evidence and the diagnoses of its runs
      (`factory diagnose`, ADR-020) as untrusted data, with read-only tools over ai-factory, and
      proposes a fix: prompts, schemas, config, code with tests. It holds no Langfuse key or token.
- [x] Its proposals are draft PRs to ai-factory, always `risk:high`, never merged by the factory;
      it never loosens a brake (prompt and `OpsGuard`), and a changed judging stage must pass its
      answer key (ADR-051) before the PR is ready.
- [ ] The factory's account accepts write access (one approval on `main` stops a self-merge; the fork is the fallback, docs/SETUP.md §19); the daily cron line.
- Acceptance: one factory fix proposed from real logs, reviewed by Daniel and merged.

### Alongside — a live view of the agents (separate concern)
- [x] `factory watch`: every model run's Pi events go to a run file as they happen; the command
      follows the newest run in a Herdr or tmux pane. A window onto the agents, never a
      dependency of the pipeline.
- [x] `factory ui` (ADR-043): one local page, through an SSH tunnel, with what waits for Daniel,
      a row per issue with why it waits, the agents at work, logs, health and spend; pause,
      run now and stop go to the tick through files it reads.
- [ ] Try Happier (self-hosted relay on the VPS behind Tailscale, pinned version, its host on the
      allowlist by PR) for the same view on the phone.

---

## Phase 4 — Auto-merge and deployments (≈ 2 weeks)

Tasks
- [ ] Auto-merge for `risk:low|medium` when all required checks pass, review approved and Jev's
      gate agrees (ADR-013, on since Phase 2 step 4); then deploys follow it.
- [x] Deploy target decided: Railway, staging + production (ADR-062).
- [x] Smoke tests after staging deploy; promotion to production; rollback and a bug issue on failure (ADR-062).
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
      before switching (regression check for the factory itself); `factory-ops` (Phase 2 step 5)
      runs it on every prompt change it proposes.
