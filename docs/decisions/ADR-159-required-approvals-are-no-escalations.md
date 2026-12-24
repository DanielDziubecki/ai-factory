# ADR-159 Required approvals are no escalations

Status: accepted (2026-12-24)

Context: ADR-128 keeps the two required approvals (the plan critic's approve and the UX designer's
finished design, both waiting for Daniel's `/approve`) out of `needs_you`, but the judge's escalation
detector (ADR-057) still counted every move to needs-human. #281 filed `escalation:plan_critic:approve`
with 30 events. The move also recorded `HumanBrief.Escalated`'s "asked a question it can't settle alone"
as its summary when the critic gave no brief, which critique.schema.json doesn't ask for on approve, and
the judge quoted that as evidence.

Decision: this extends ADR-128 to the escalation detector and to the move's summary.
- `Detectors.Escalations` leaves out every event where `Metrics.IsRequiredApproval` is true. The rule is
  ADR-128's, unchanged, in one place: a new overload on (from, stage, outcome, actor) that the event
  version calls. A near miss (no `from_status`, another `from_status`, the system actor) still counts, as
  do escalations from the same stages.
- `IssueStage` records the stage's own brief as the summary of a required approval, and without one the
  factory's sentence `HumanBrief.SignOff`: the plan or design waits for `/approve`, `/answer` with what
  to change, or `/reject`. Other moves to needs-human keep `HumanBrief.Escalated`.

friction.yml, the fingerprints, the transitions, the metrics and the panel are unchanged. Old events keep
their summaries; leaving them out of the detector is enough.

Consequences: an open friction issue for a sign-off kind loses its finding and is closed by Daniel. A
stage that sends work to Daniel through a real escalation is still judged as before.
