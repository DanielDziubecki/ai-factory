# ADR-154 The scheduler picks what triage or Daniel accepted, whoever opened it — amends ADR-056

Status: accepted (2026-12-22)

Context: triage moves an accepted issue from `proposed` to `planned`, but the scheduler took only the tickets of an approved
plan and the issues the factory's own account opened with `source:agent` or `source:human` (ADR-056, ADR-064). An issue Daniel
opened passed triage and then stopped for good, and nothing said so. ai-factory #223 waited like that from 21 December, and
job-radar #89 from 19 December. A failed deploy's bug (`source:production`, job-radar #152) stopped the same way.

Decision:
- After the plans' tickets, both lanes also move an issue whose acceptance the factory's own event log records: a move into
  `planned` from `proposed` (triage) or from `needs-human` (a human's command). The author and the source label don't matter then.
- The label alone is not enough. Anyone with triage rights can set `status:planned`; only the factory writes the event log.
- They take their turn with the factory's own issues, `priority:high` first, then oldest first, within the same WIP limits.
- An open issue in `planned` or `ready` that no lane will move is named in a warning in the panel, and its row says what to do.

Rejected:
- Trusting Daniel's GitHub account as the author: new work would skip both triage and the plan critic.
- Moving unclaimed issues back to `proposed` automatically: a status a human set may be a deliberate hold.

Consequences:
- Issues accepted earlier start as soon as this is deployed. Close those that are out of date first.
- An issue's text can still change after triage. Every stage reads it behind its own injection gate, as with any other ticket.
