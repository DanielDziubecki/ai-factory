# ADR-157 Sibling tickets on the same database schema are sequenced, not built in parallel — amends ADR-076, ADR-086

Status: accepted (2026-12-23)

Context: in job-radar, `#300` and `#301` depended only on `#299` and both added the column
`application_helper_submits.kind`. The spec critic of `#301` noted the shared column as `minor` and approved, so both
were built at once, and PR #337 and PR #338 each created a migration `20270107090000_AddUsageKind(s)`. They collided at
merge, cost conflict rebuilds and needed Daniel. ADR-076 asks the planners for a wide graph and says nothing about a
shared schema; ADR-086 makes "migration order" a spec finding; and an MVP's brief (ADR-097) makes order `minor` for the
plan critic, so no stage was told to stop such a pair.

Decision:
- The idea planner (Rule 3) adds a `depends_on` edge between two tickets of a milestone that add or alter the same
  database table, column, constraint or migration. Tickets on unrelated schema or files stay parallel (ADR-076 holds).
- The plan critic (Check 3, Ordering) reports two tickets that can be built in parallel (no `depends_on` path between
  them) and touch the same database table, column, constraint or migration as a `major` ordering finding, which the
  planner fixes by adding the dependency. One ticket's own migration mechanics stay a spec finding (ADR-086 holds).
- The spec critic (Check 7) compares the spec's schema changes with the milestone's other tickets not yet on main,
  judging from their titles and `depends on` keys and from the checkout. A shared table, column, constraint or migration
  with a parallel sibling is never `minor`: it is at least `major`, names the sibling's issue number and the shared
  object, and suggests that only one of the two tickets makes the schema change.
- The MVP exception: the MVP brief (`ProductRegistration.MvpBrief`) and both critics' MVP paragraphs keep such a
  parallel pair `major` for an MVP too, since a merge collision costs more than the round that prevents it.

Rejected:
- A `depends_on_issues` field in `critique.schema.json` that the spec critic fills and `StageCommand` stores in a
  `PlanStore` `ExtraDependencies` map the scheduler and `DependencyGate` (ADR-155) read: it opens a path from model output
  into the scheduler, and it is a second concern for one PR (AGENTS.md rule 7). Deferred by triage; proposed again
  if the prompt rules don't stop the next collision.
- A critic writing ADR-079 `Waits for: #N` lines into issue bodies: critics don't edit issues.

Consequences:
- A collision is stopped where the dependency graph is made, at plan time, and the spec critic's finding sends the
  refiner to leave the schema change to one ticket. A collision the spec critic finds does not hold the developer by itself.
- The prompt edits are in `factory/**`, which the factory never pushes, so Daniel applies them from the PR. The text:
  - `factory/prompts/idea-planner.md`, Rule 3, after "be able to start together.": "Two tickets of the milestone that
    add or alter the same database table, column, constraint or migration need a `depends_on` edge between them, the
    later one building on the earlier one's schema: in parallel each writes its own migration and they collide at
    merge. Tickets on unrelated schema or files stay parallel."
  - `factory/prompts/plan-critic.md`, Check 3, after its first two lines: "Two tickets that can be built in parallel (no
    `depends_on` path between them) and add or alter the same database table, column, constraint or migration are a
    `major` ordering finding: the planner fixes it by adding the dependency. One ticket's own migration mechanics stay
    a finding for its spec." The MVP paragraph's "ticket sizes, order and polish are `minor`." becomes "ticket sizes,
    order and polish are `minor`, except a parallel pair touching the same database table, column, constraint or
    migration (Check 3), which stays `major` for an MVP too." The spec-findings list reads "deploy, rollout and
    migration order within one ticket, rollback, …".
  - `factory/prompts/spec-critic.md`, a new Check 7: "Shared schema: compare the spec's schema changes with the
    milestone's other tickets that aren't on main yet. Judge from each sibling's title and `depends on` keys in the
    milestone input and from the checkout, and say what you inferred rather than claim more. When the spec and a
    sibling with no `depends_on` path between them add or alter the same database table, column, constraint or
    migration, that is never `minor`: the finding is at least `major`, names the sibling's issue number and the shared
    object, and suggests that only one of the two tickets makes the schema change." The MVP line under Proportion
    gains "A shared schema with a sibling (Check 7) stays `major`."
- `factory/prompts/planner.md` (product-plan milestones) is not changed here.
