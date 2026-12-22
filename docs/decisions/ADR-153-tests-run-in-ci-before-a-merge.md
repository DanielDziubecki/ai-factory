# ADR-153 The executor leaves the tests to the PR's CI when the merge gate waits for it — amends ADR-026

Status: accepted (2026-12-22)

Context: one change ran the product's whole `make check` at least four times: by the developer, by the executor before the push
(ADR-026), in the PR's CI and in main's CI. For job-radar the executor's run took a median of 2 minutes on 17 December 2026 and
11.6 minutes on 22 December, as the tests grew and up to three runs shared the sandbox. The PR, its CI and its review wait for it.
It stopped 9 of 232 developer runs. Since ADR-036 and ADR-151 red CI goes back to the developer by itself, before or after a review.

Decision:
- A product may name a shorter command in its `sandbox.env`: `CHECK_BEFORE_CI`, an argument list run without a shell.
- The executor runs it instead of `models.yml workspace.check` only while the merge gate covers the product. The gate merges
  nothing until every check passed on the reviewed commit. For any other product the whole check runs as before.
- job-radar runs `make restore format build`. A change that doesn't build or isn't formatted never leaves the sandbox.
- The clean worktree, the secret scan, the bundle, the branch's start on main and the protected paths are checked as before.
- The developer still runs `make check` and may not report done while it fails.

Rejected:
- Dropping the tests from the PR's CI, or merging before it is green: that run is the one the factory can trust.
- Making it the default: a product without CI on its PRs, or without the gate, would lose its only independent test run.

Consequences:
- About 10 minutes less before each PR and round, and less memory used in the sandbox.
- Broken tests the executor used to catch, about 4 in 100 runs, now show up in CI. They cost a round of the review loop, sometimes
  a review that ran beside CI, and the first one is no longer a free retry (ADR-110).
- `factory metrics` shows whether red CI on PRs stays rare. Removing the line from `sandbox.env` brings the whole check back.
