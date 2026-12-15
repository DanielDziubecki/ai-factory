# Observability

Two things are observed: the **products** the factory ships, and the **factory itself**.

## Factory: events
Every stage run appends one event to `events.jsonl` (schema:
`factory/schemas/event.schema.json`). Fields: ticket, repo, stage, attempt, actor,
model, outcome, from/to status, risk tier, tokens in/out, cost, duration, trace id,
injection_suspected, error.

Events are the source for metrics and for replaying a ticket's history.

Since ADR-041 events also have:
- `id`, on every event: its own id. A writer that appends the same event twice writes one line.
- `job_id`: one id for every event of one stage run (the injection gate, the run, the move, a
  crash) or of one command. Group by it to see one piece of work. The tick's own moves and the
  merge gate's events have none.
- `started_by`: `tick` (cron, or a tick a command woke), `human` (`factory stage` by hand) or
  `command` (a comment command). The merge gate's events don't say yet.
- On a stage run: `revision`, `factory_sha`, `pi_version`. The Revision is one sha256 over what
  shapes the run: `_common.md`, the role's prompt, its skills in config order, its output schema,
  its block in `models.yml` (role, provider, tool set, harness) and in `budgets.yml` (its timeout
  and run estimate, the loops). Text is hashed with LF line endings; YAML as canonical JSON, so a
  comment changes nothing. `factory revision [--role R] [--labels L]` prints the hash now and its
  parts: two runs with the same Revision ran the same instructions.

The tick journals its decisions to do nothing (ADR-041): a wait that outlasts the tick (waiting
for a human, a retry pause, a config problem) is an event `stage: tick`, `outcome: waits`, with
its `reason`, written once per reason per issue, not every round. Waits inside one tick (a run
still going, no free slot) stay in `tick.log` only. These events are never a run, a move or the
issue's last word: the plan, the daily run count, `factory status` and the summary leave them
out (`EventReader.IsWait`).

Lines written before ADR-041 have none of these fields and stay valid.

## Factory: traces
One trace per ticket. The trace id is stored in a hidden HTML comment in the issue body
(`<!-- factory-trace: … -->`) so every stage run joins the same trace.

| Span | Attributes |
| --- | --- |
| `factory.ticket` (root) | `factory.issue`, `factory.repo`, `factory.source`, `factory.type` |
| `factory.stage.<name>` | `factory.stage`, `factory.attempt`, `factory.outcome`, `factory.risk_tier` |
| stage trace metadata (Langfuse) | `product`, `role`, `issue`, `skills`, `outcome`, and since ADR-041 `revision`, `factory_sha`, `pi_version`, `job_id`, `started_by` |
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
