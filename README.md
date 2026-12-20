# Software Factory

An autonomous software delivery pipeline running on a single VPS. Tickets are planned,
refined, critiqued, implemented, reviewed, deployed and observed by AI coding agents.
A human makes only the critical decisions.

New here? [How the factory works](docs/HOW_IT_WORKS.md) explains the stages, ticket statuses, human decisions and brakes in plain English, with diagrams.

```
product plan ─► tickets ─► refine ─► critique ─► develop ─► verify ─► cross-review
      ▲                                                                   │
      │                                                         risk gate (deterministic)
      │                                                                   │
      └── production errors ◄── observe ◄── deploy (auto / canary / human) ◄┘
```

## Principles

1. **Deterministic gates decide what is critical.** Risk tiers come from rules over the
   diff (paths, size, dependencies). A model may raise a tier, never lower it.
2. **Different model reviews than wrote.** Author and critic are always different models.
3. **Brakes before accelerators.** No auto-merge or auto-deploy until tests, types, lint,
   secret scanning and review gates exist and are required.
4. **Agents never hold deployment secrets.** Per-stage, least-privilege tokens. Everything
   an agent reads from issues, logs or production errors is untrusted data.
5. **Everything is an event.** Each stage transition is an append-only event and an
   OpenTelemetry span, so every ticket's journey can be replayed and measured.
6. **Bounded loops.** Every loop has a round limit, a token budget and a circuit breaker.
   Exceeding any of them escalates to a human.

## Repository layout

| Path | What it is |
| --- | --- |
| `START_HERE.md` | How to begin building this in a new session (includes the bootstrap prompt) |
| `docs/ARCHITECTURE.md` | Pipeline, states, components, visibility |
| `docs/BUILD_PLAN.md` | Phased build plan with acceptance criteria |
| `docs/DECISIONS.md` | Architecture decision records ADR-001 to ADR-120 and open decisions |
| `docs/decisions/` | Architecture decision records from ADR-121, one file each |
| `docs/SECURITY.md` | Threat model and controls |
| `docs/OBSERVABILITY.md` | Events, spans, metrics, dashboards |
| `AGENTS.md` | Rules for any agent working on this repository |
| `factory/config/` | Labels, transitions, risk rules, budgets, model roles |
| `factory/prompts/` | System prompts for each agent role |
| `factory/skills/` | Skills the executor adds to a role's prompt, adapted from upstream and pinned (ADR-028) |
| `factory/schemas/` | JSON Schemas for every structured agent output |
| `src/Factory.Core/Risk/` | Deterministic risk classifier and NuGet dependency diff (tested) |
| `src/Factory.Cli/` | `factory` CLI: `factory risk`, `factory deps-added`; Phase 2 adds `factory stage` |
| `tests/Factory.Core.Tests/` | xUnit tests |
| `scripts/` | Label setup, VPS readiness check |
| `templates/product-repo/` | Files to copy into each product repository the factory works on |

## Status

Phase 0 (design) is done and the risk classifier is implemented and tested
(`dotnet test`: 47 tests). Start with `START_HERE.md`.

Stack: .NET 10, C#, xUnit, YamlDotNet. Products built by the factory are .NET too.
