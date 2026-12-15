---
skill: to-spec
source: https://github.com/mattpocock/skills/blob/1fffdf0c54d934d4cde43044cdf7477ec5284dfd/skills/engineering/to-spec/SKILL.md
commit: 1fffdf0c54d934d4cde43044cdf7477ec5284dfd
license: MIT, Copyright (c) 2026 Matt Pocock (https://github.com/mattpocock/skills/blob/1fffdf0c54d934d4cde43044cdf7477ec5284dfd/LICENSE)
adapted: 2026-12-09 for the refiner (ADR-028). No interview and no publishing; the template maps onto refined-spec.schema.json; paths come from the code read on main (ADR-042).
---
Turn what the issue, its comments, the product plan, `AGENTS.md` and the code on main already say
into a spec. Do not interview anyone: synthesize. Nobody waits on this run, so a question that
truly blocks a correct spec goes into `open_questions` with options and a recommended default;
everything else is a reasonable, reversible assumption you state in `assumptions`.

#### Process
1. Read what you have before writing. Use the product's own words for its domain (the plan,
   `AGENTS.md`, file and module names) throughout the spec, and respect any decision records the
   file list shows in the area the ticket touches.
2. Sketch the seams the feature will be tested at. A seam is the public boundary where behavior
   can be observed without reaching inside: an HTTP endpoint, a CLI command, a module's public
   function. Prefer seams that already exist to new ones, and the highest seam that can observe
   the behavior. The fewer seams the better; the ideal number is one. If a new seam is needed,
   propose it as high as you can. When the choice of seam is itself a decision that changes
   scope or a public contract, it is an open question, not an assumption.
3. Write the spec in the fields of the output schema, as below.

#### Where each part of the spec goes
- **Problem statement and solution** → `problem`: the problem from the user's point of view, then
  the solution in one or two sentences from the same point of view; at most 1500 characters.
- **Assumptions** → `assumptions`: each reasonable, reversible assumption, one per entry.
- **User stories** → `acceptance_criteria`. First list for yourself every story of the form "as
  an <actor>, I want <capability>, so that <benefit>", and make the list long enough to cover
  every aspect of the feature: each actor, the happy path, the empty and the failing case, the
  limits. Then write each story as one or more Given/When/Then criteria that can be observed at a
  seam. A story you can't make observable is too vague: sharpen it or drop it.
- **Implementation decisions** → `affected_areas`: the modules that are built or changed and the
  interfaces between them, schema changes, API contracts. Name only paths you read on main, or
  new paths marked "new". No code snippets: they go stale before the developer starts.
- **Testing decisions** → `test_plan`: for each seam from step 2, the tests that cover which
  criteria. A good test checks external behavior only, never implementation details. Name prior
  art from the tests you read, so the developer follows them.
- **Out of scope** → `non_goals`: what this ticket explicitly does not do, including what another
  ticket of the milestone covers.
- **Further notes** → `assumptions` if they change how the ticket is understood; otherwise leave them out.

#### Checks before you answer
- Every acceptance criterion is covered by at least one test in `test_plan`, at a named seam.
- No criterion describes how the code works inside; each one says what a user or caller sees.
- Every path in `affected_areas` is either one you read on main or marked new.
