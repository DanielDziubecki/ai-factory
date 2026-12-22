# ADR-145 Every stage reads the product's knowledge base, and every ticket keeps it true

Status: accepted (2026-12-22)

Context: a stage starts without memory and searches the same code again. job-radar got a small knowledge base for this: an
index, `docs/features/README.md`, and one short map per area. Only its AGENTS.md named it, and nothing in the factory
told a stage to keep it true, so it would age from the day it was written. New products had none.

Decision:
- The path is the same for every product. When the index exists on main, every issue stage gets it as an input, next to
  AGENTS.md. A product without it sees no change.
- `_common.md` says what it is: read an area's map before searching, and trust the code where they differ.
- The developer keeps it in the ticket's own PR: fix a line the change makes false, add a trap that cost a round, add at
  most one map for an area without one. The reviewer checks the changed areas' maps.
- A map error is `minor`: it never costs a round by itself. Traps come from real rounds, so the base grows where tickets fail.
- The product template has the index with the rules, so a new product starts with the process and no content.

Rejected:
- A nightly run that rewrites the maps: it would read the whole code again, and nobody would review what it changed.
- Every map as an input: most tickets touch one area.

Consequences:
- Each stage reads one more page, and some PRs change a map too. A PR's own check of paths and names stays the product's test.
- Whether it pays is measured, not assumed: the judge compares each stage's use over time (ADR-146). If use doesn't fall in
  the areas with maps, drop the maps.
