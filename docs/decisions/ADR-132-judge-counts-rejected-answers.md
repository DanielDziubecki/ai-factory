# ADR-132 The judge counts answers the schema rejected, per stage

Status: accepted (2026-12-21)

Context: ADR-130 and ADR-131 came from a Langfuse export Daniel made by hand. Between 2026-12-14 and
12-21, 40% of refiner runs and a third of developer runs had their first answer rejected by the schema,
and each rejection reran the whole stage. The judge (ADR-057) never saw this:
- `stage_failure` counts only runs that ended with no valid output, and most retries ended well;
- `cost_outlier` compares a run with its stage's median, and the median already held the retries;
- the event kept only the attempt count, not what the first answer broke.

Decision:
- `StageRunner` writes the first rejected answer's schema errors into the run's event, as `rejected`
  (event.schema.json): masked, one line, at most 600 characters.
- The judge gets a detector, `rejected_output` (friction.yml `detectors.rejected_output`). A stage
  where more than `share_above` of the window's runs, on at least `min_runs` runs, carry `rejected` is a
  finding. The finding has one issue per stage, with the runs as evidence. Its text names the three
  rules broken most, with array indexes folded (`/assumptions/N`), and leaves out the retry note's
  "yours has" lengths. Under the share, the finding has no evidence, so an open issue's count falls.
- Defaults: `min_count: 5`, `share_above: 0.2`, `min_runs: 10`.
- Only events with `rejected` count. Older events have only `attempt`, and their retries ran before
  ADR-130 and ADR-131 changed what is rejected, so counting them would file a week of findings that
  those ADRs already settled.

Consequences:
- A prompt and schema that disagree, such as a limit the prompt doesn't state, a field it leaves out, or
  two rules that contradict each other, now reach the factory's friction issues and factory-ops without
  anyone exporting traces.
- The first findings can come about a week after this ships, once the window holds enough new events.
