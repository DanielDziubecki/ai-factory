# ADR-128 Required plan and design approvals are counted apart from needs_you

Status: accepted (2026-12-21)

Context: `needs_you` (ADR-083) counted every move to needs-human, so the plan critic's approve (a plan
waits for Daniel's `/approve`) and the UX designer's finished design (ADR-063) counted as friction. The
judge (ADR-084) held that share to friction.yml's limit and cited those same moves as its evidence. On
job-radar the share passed 40% (#221) and Daniel could not tell how much of it was routine sign-offs.

Decision:
- A required approval request is exactly one of two transitions.yml moves: `plan-review` → `needs-human`
  by `plan_critic` on `approve`, and `design` → `needs-human` by `ux_designer` on `done` (the event's
  `from_status`, `to_status`, `stage`, `actor` and `outcome` all match). Any other move to needs-human,
  an escalation from the same stage or a record missing one of those fields included, is not one.
- `needs_you` leaves required approval requests out of its numerator and its question count. A new
  share, `required_approvals`, counts them over the same sample: the issues a stage ran on in the window.
  A ticket counts once per share; a ticket with both kinds of move counts in both.
- `Metrics.Against("needs_you")`, the judge's evidence, leaves them out too. It still cites moves on
  issues without a run in the window, as before.
- `required_approvals` has no limit: the judge never files it, and the panel shows it only in the
  definitions table, under `needs_you`, without a chart or a better/worse trend.
- `waited_for_you` is unchanged: a sign-off wait still counts in full.

friction.yml's `needs_you_above`, its minimum sample, the fingerprint `metric:needs_you:<repo>`, the
approval rules and the transitions are unchanged.

Consequences: `needs_you` drops on products with many plans and designs, and its history before this
change is not comparable; both windows are recomputed from the event log, so the panel's "week before"
uses the new definition too. A product whose sign-offs pile up shows it in `required_approvals` and in
`waited_for_you`, not as friction.
