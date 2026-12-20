# ADR-121 One file per ADR from ADR-121 on

Status: accepted (2026-12-20)

Context: every pull request that changes the factory's behavior adds an ADR, and until now each one was
appended to the end of `docs/DECISIONS.md`. In the week to 2026-12-20, 118 commits touched that file.
Two pull requests open at once always collided at its last lines, so almost every second merge needed a
conflict fix by hand. One such fix on 2026-12-20 pushed conflict markers into the file.

Decision: from ADR-121 each decision is its own file, `docs/decisions/ADR-NNN-short-slug.md`, starting with
`# ADR-NNN <title>` and a `Status:` line. `docs/DECISIONS.md` keeps ADR-001 to ADR-120 and the open
decisions. An accepted ADR is still never rewritten, only superseded by a newer one. `AGENTS.md`, the
factory-ops prompt and the docs that link the decisions point to both places.

Consequences: pull requests that each add an ADR touch different files and no longer conflict. Two of them
can still pick the same number: whoever merges second renumbers their file. A test fails if
`docs/DECISIONS.md` gains an ADR above 120, or if a file in `docs/decisions/` doesn't match its heading.
