# ADR-170 A PR that lost a conflict merges first — amends ADR-099, ADR-166

Status: accepted (2026-12-28)

Context: household PR #18 (73 files) was approved three times on 28 December 2026 and conflicted with `main` each time. While
its rounds ran, smaller PRs merged, each changing files it changes too: #16, #15, then #24, #17 and #25. After the two rebuilds
of ADR-099 it waited for Daniel, whose only possible answer was to resolve the conflict again. The gate offers each PR
as soon as it is ready, so the biggest change, with the longest rounds, loses every time and costs the most to redo.

Decision:
- An approved, green PR waits in the gate, before `ready-to-merge`, while another issue's PR that lost a conflict with `main`
  earlier is in `in-dev`, `in-review` or `ready-to-merge` and changes at least one of the same files. So neither the factory
  merges it nor is Daniel asked to.
- The first to lose goes first, and keeps its place when it loses again. The order is strict, so two PRs never wait for each other.
- The wait ends two hours after the other issue last went into development (`MergeGate.ConflictFirst`), and at once
  when it moves to `needs-human`. A PR that can't be read holds nobody up: this is an order, not a brake.
- The round after an `/answer` to a PR the gate gave to Daniel because it conflicts starts from the approved commit too,
  as after the gate's own `conflicts_with_main` (ADR-166 left every `/answer` out). The factory's note tells the developer that
  the answer is followed as well, and wins where it asks for more. After any other escalation the round builds from `main`.

Rejected:
- More rebuilds (`ConflictRebuilds`): it loosens a brake and pays for each lost round.
- Holding every PR, not only those that share a file: it stops unrelated work.
- Asking git whether the two really conflict: the other PR's next commit doesn't exist yet.
- Carrying the work after `/rebuild`: it is for a PR held at the merge step, for any reason Daniel has (ADR-158).

Consequences:
- The conflict isn't gone. A PR that waited may conflict once the first has merged, and then takes its own round. It is the
  one that hasn't lost yet, and usually the smaller one.
- A ready PR can merge up to two hours later. Daniel can still merge it by hand on GitHub.
- No brake changes: checks, review, risk, Jev, the daily limit and the two rebuilds stay.
