# Observability

Two things are observed: the **products** the factory ships, and the **factory itself**.

## Factory: events
Every stage run appends one event to `events.jsonl` (schema:
`factory/schemas/event.schema.json`). Fields: ticket, repo, stage, attempt, actor,
model, outcome, from/to status, risk tier, tokens in/out, cost, duration, trace id,
injection_suspected, error.

Events are the source for metrics and for replaying a ticket's history.

## Factory: traces
One trace per ticket. The trace id is stored in a hidden HTML comment in the issue body
(`<!-- factory-trace: … -->`) so every stage run joins the same trace.

| Span | Attributes |
| --- | --- |
| `factory.ticket` (root) | `factory.issue`, `factory.repo`, `factory.source`, `factory.type` |
| `factory.stage.<name>` | `factory.stage`, `factory.attempt`, `factory.outcome`, `factory.risk_tier` |
| `gen_ai.*` child spans | follow OpenTelemetry GenAI semantic conventions (`gen_ai.request.model`, `gen_ai.usage.input_tokens`, …) |

Langfuse receives the LLM-level detail; each issue comment links to its Langfuse trace.

## Factory: metrics (Grafana "Factory" dashboard)
| Metric | Why |
| --- | --- |
| Tickets per status (gauge) | Where work is piling up |
| Cycle time `planned → deployed` (p50/p90) | Throughput |
| Cost per ticket and per stage | Spend control |
| Spec rounds and review rounds per ticket | Prompt/spec quality |
| Escalation rate, time waiting on human | How autonomous it really is |
| Auto-merge rate by tier | Trust level |
| Rollbacks, reopened fingerprints | Quality of what ships |
| Human edits on agent PRs (commits by humans) | Hidden human effort |
| `injection_suspected` count | Security signal |

Alerts: monthly budget at 80%, `needs-human` older than 24 h, stage failure rate > 20%
in 1 h, any rollback.

Until Grafana exists, the tick sends the first ones itself as ntfy pushes (ADR-040), each once per
episode: 80% and 100% of `monthly_usd`, the failure-rate pause, and a stuck ticket (12 h in a
stage's status, 48 h waiting for a human; `budgets.yml stalls`). Spend is the sum of the events'
`cost_usd`. To see it by hand:

```bash
jq -s '[.[] | select(.ts >= "2026-12") | .cost_usd // 0] | add' ~/.local/state/factory/events.jsonl
```

## Products
- OpenTelemetry SDK in every service (traces, metrics, logs) → Collector → Grafana.
- Error tracking (GlitchTip/Sentry) with the OTel trace id attached to each event.
- SLOs per service (error rate, p95 latency) drive canary rollback decisions.

## Stack on the VPS (Phase 4)
- `grafana/otel-lgtm` image for a single-node start (Collector, Tempo, Loki, Prometheus/Mimir, Grafana).
- Langfuse Cloud, Hobby plan, EU region (ADR-015). Its keys live in a collector on the VPS and in
  the `main`-only GitHub Environment, never in a sandbox.
- Check VPS RAM before adding ClickHouse-based tools.
