# ADR-159 A deterministic delivery ETA range for the open tickets

Status: accepted (2026-12-23), amended by [ADR-180](ADR-180-time-left-is-wall-clock.md): wall-clock samples, drawn rounds, and what is counted

Context: the panel showed backlog progress (ADR-111) and what a merged ticket took (ADR-114), but not how long the
open tickets will take. Daniel had to combine statuses, budgets.yml's `wip_refining`, `wip_in_dev` and
`tick_parallel`, the plans' `depends_on`, the waits in issue text (ADR-079) and recent cycle times in his head (#272).
(ADR-157 and ADR-158 were taken while this was specified, so the next free number is used.)

Decision:
- `DeliveryEta` (src/Factory.Core/Ui/DeliveryEta.cs) is pure: the same events, issues, dependencies, limits and time
  give the same result, with no GitHub, network or model call. `/api/state` computes it from what it already reads.
- Segments are measured from the moves (`to_status`) of the tickets merged in the last 30 days: `refining → ready`,
  `critique → ready`, `design → ready`, `in-dev → merged`, `in-review → merged`, `ready-to-merge → merged`, each from
  the first move into the start to the first later move into the end, minus every stay in `needs-human`. The core
  lanes (`refining → ready`, `in-dev → merged`) need 3 samples in the product's repo, else every repo's
  (`cross_product_fallback`); with fewer than 3 there too the result is `sufficient: false` with no hours. A sub-segment
  with fewer than 3 samples takes its lane's quantile; the design segment takes the ux_designer runs' `duration_ms`,
  and 0 without any. Quantiles are `Metrics.Quantile` (nearest rank), the hours rounded to 0.1 h.
- Counted: open tickets in planned, refining, critique, ready, design, in-dev, in-review and ready-to-merge. Apart:
  `waiting_for_you` (what the panel lists under Waits for you: needs-human, a held ready-to-merge, an approved PR
  without the merge gate), `blocked_on_human` (depends on one of those, transitively, or is in a dependency cycle,
  which only Daniel can untangle), `unclaimed` (ADR-154, or depends on such a ticket or on an open issue outside the
  queue). A ticket in an active status has the automated time already spent there taken off, never below 0.
- The simulation runs twice, at every segment's p50 and at its p75: per product a spec lane (refining, critique,
  `wip_refining`) and a dev lane (design, in-dev, in-review, `wip_in_dev`); all active tickets share one
  `tick_parallel`; ready-to-merge takes no slot. A planned ticket starts its spec once its dependencies are in-dev or
  later (ADR-091), a ready ticket its build once they are merged (ADR-155). An area:ui ticket without an approved
  design (as `EventReader.DesignOf` reads it) gets the design segment first. Order: already started, priority:high,
  issue number. The product's ETA runs its tickets alone with the whole `tick_parallel`, so it is optimistic while
  other products run; the factory's runs them all together on every repo's samples.

Why:
- Human waits are left out because they are Daniel's time, not the factory's: they would make the estimate depend on
  when he looks, and the tickets that wait on him are shown as counts instead.
- A range, p50 to p75, because a point estimate from a few dozen samples claims a precision it hasn't; the likely and
  the cautious value together say how sure it is.
- An active limit reset (ADR-152) is a factual note, not an offset: whether the pool's other providers carry the work
  isn't known, and a guessed delay would be a made-up number.

Known bias: for a product without the merge gate, `in-dev → merged` includes the time an approved PR waited for
Daniel's merge outside needs-human. Pauses and brakes (daily runs, monthly spend, breaker) don't change the ETA; the
panel shows them as holds.
