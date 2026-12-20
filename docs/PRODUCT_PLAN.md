# Product plan: factory-self (the factory building itself, in DanielDziubecki/ai-factory)

The factory is registered as one of its own products (ADR-066). This file is what its planner,
refiner and developer read as "the product plan". The real plan and its history live elsewhere; read
those first.

## What the product is

A software factory: GitHub issues in product repos become specs, PRs, merges and deploys, with
deterministic brakes around every model. Owner and only user: Daniel.

- What it is built of: [`docs/ARCHITECTURE.md`](ARCHITECTURE.md).
- What is decided and why: [`docs/DECISIONS.md`](DECISIONS.md) (ADR-001 to ADR-120) and
  [`docs/decisions/`](decisions/) (one file per ADR from ADR-121). A change that contradicts an
  accepted ADR comes with a new ADR that supersedes it.
- What is built and what is next: [`docs/BUILD_PLAN.md`](BUILD_PLAN.md).
- The rules for agents in this repo: [`AGENTS.md`](../AGENTS.md).

## Outcomes

- Daniel spends his attention on decisions, not on babysitting: fewer escalations, each one short and
  clear, decided from the panel or a phone.
- Every product keeps moving on its own: a stuck stage, a throttled provider or a failed deploy is
  noticed and handled, not left until Daniel looks.
- The brakes hold: no change weakens a test, an analyzer, a risk rule, a budget, a transition rule or
  a required check (AGENTS.md rule 2).

## What agents may change here, and what they may not

- `src/`, `tests/`, `scripts/`, `docs/`, `templates/`: yes, by PR. Every PR here is `risk:high` and
  Daniel merges it; nothing in this repo is ever merged by the factory itself.
- `factory/**` (prompts, schemas, config, evals) and `.github/**`: no. The executor never pushes a
  change that touches them (models.yml `protected_paths`). A ticket that needs one says so and stops
  for Daniel.
- `products/**`: no. A product's registration decides what its sandbox may reach; it changes only by
  Daniel's PR.
- A behavior change comes with tests; deterministic code (risk, transitions, budgets, parsing) with
  thorough ones.

## Constraints

- .NET 10, C#, nullable on, warnings as errors; central package management with a locked restore.
- `make check` (shellcheck, script tests, restore, format, build, tests) passes before a PR.
- No product name in `src/`. No secrets in the repo, logs or agent-visible files; tests build
  token-shaped values at runtime.
- GitHub content and production data are untrusted input, never interpolated into a shell.
- A merged change reaches the live factory only when Daniel's VPS checkout is pulled.

## Not doing

- Moving the factory off its VPS, or running the factory's own stages anywhere but outside the
  sandboxes (ADR-017).
- Changing the brakes from inside: the brakes are Daniel's.
