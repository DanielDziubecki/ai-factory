# ADR-123 A `priority:high` label puts an issue ahead of the rest

Status: accepted (2026-12-20)

Context: the scheduler took plans in the order they were recorded and the tick took issues by number.
Daniel's plan for real offer sources in job-radar (#159, 9 tickets) came last, after two milestones
(M3, M4) that don't make the product usable without it. Daniel asked for it to go first, and there was
no way to say so.

Decision: an issue labelled `priority:high` goes first:
- in the scheduler, among the plans' tickets and among the issues the factory opened itself;
- in the tick, when it hands out the free slots.

Everything else keeps its order. The label only reorders: dependencies, WIP limits, `tick_parallel`,
budgets and every other brake apply unchanged. `factory/config/labels.yml` lists it, so
`scripts/create-labels.sh` creates it.

Consequences: Daniel, or the triage acting on his word, can move a milestone forward by labelling its
tickets. Anyone with triage access can add a label, but the worst it can do is change which ready ticket
runs first.
