# ADR-155 A developer starts on the latest main, and only once what it builds on has merged — amends ADR-026, ADR-079

Status: accepted (2026-12-22)

Context: many of job-radar's stops for Daniel were developer runs that started from a stale `main` or before a
ticket they depend on had merged. The developer's worktree was added at the name `origin/main` after a plain
`git fetch origin main`, with nothing checking which commit that was. A plan's `depends_on` was checked only when
the scheduler moved a ticket from `ready` to `in-dev`; an issue back in `in-dev` after `/answer`, a review's
changes or a conflict with main was not checked again. A run started by hand checked nothing, and the panel's
plan didn't see ADR-079 waits at all, since it read no issue body.

Decision:
- The developer's worktree (and the UX designer's, which uses the same preparation) is built from a forced fetch
  `+refs/heads/main:refs/remotes/origin/main` with `--no-tags`. The fetched ref must resolve to a full commit,
  the worktree is added at that commit itself, and its `HEAD` must equal it. Otherwise the run stops before any model runs.
- The developer role (the role whose workspace is `Development`) waits while an issue it builds on is open and not
  in `status:merged` or `status:deployed`. These are its ADR-079 waits and the issues of its plan ticket's
  `depends_on` keys. A key whose ticket was never created names no issue, and an issue never waits for itself.
- The tick plans that as a wait with ADR-079's reason, "it waits for #N to merge or close", even after a run
  request from the panel. `factory stage developer` checks the same on GitHub before the budget, the injection gate
  and the workspace. A blocked run prints the wait and exits 3 with no event, comment or move. `--dry-run` doesn't check.
- The panel's plan reads the issue bodies and the plan records, so its row says what the issue waits for.

Rejected:
- Adding plan dependencies to ADR-079's waits for every stage: the spec stages write one level ahead (ADR-091).
- Escalating a blocked developer run: the wait ends by itself when the dependency merges.

Consequences:
- An issue in `in-dev` can wait there for a dependency, and the stall brake still counts its hours (a separate ticket).
- A failed GitHub read in the stage's check stops the run with an error instead of starting it.
