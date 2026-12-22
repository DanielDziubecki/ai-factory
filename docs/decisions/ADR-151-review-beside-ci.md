# ADR-151 The review runs beside CI, and CI that fails after an approval goes back to the developer — amends ADR-030, ADR-035, ADR-036

Status: accepted (2026-12-22)

Context: the reviewer waited for every check on the PR (ADR-036). On 22 December 2026 it started a median of 11 minutes after
the PR opened, in 16 reviews of the last 24 hours, and then took under a minute. The wait came back in every round. The
executor has already run the same `make check` and the secret scan before it pushes, so CI rarely says anything new: it failed
before 4 of the last 100 reviews.

Decision:
- While checks run, the review starts as soon as every check in attention.yml `jev.send_after_checks` (the secret scan) passed.
- Only for a product the merge gate covers. The gate still merges nothing until every check passed on the reviewed commit; for
  any other product Daniel would see an approved PR whose CI isn't known yet, so there the review waits as before.
- Not on the review loop's last round: that round can hand the PR to Daniel, or to the gate as if approved, so it reads green CI.
- CI that fails after the approval moves the issue `in-review → in-dev` by the merge gate (`ci_failed`), with the failed jobs' log
  tails as the latest review. Before, that went to Daniel (`checks_failed`), because it hardly ever happened. It counts as a round
  of the review loop, like red CI before a review.
- At most twice since Daniel last decided; the third time waits for him. A secret scan that never ran, or a failed status with no
  check run behind it, still goes to him at once.
- The panel doesn't list an approved PR as waiting for Daniel when the merge gate covers the product.

Rejected:
- Dropping CI for factory PRs, or merging on the executor's own check: weakens a brake.
- Starting before the secret scan passed: it takes seconds, and a diff with a secret must not reach another model.

Consequences:
- About 10 minutes less per review round. A review is wasted when CI then fails, about 4 in 100.
- A review that asks for changes may send the issue back while CI still runs; the developer then doesn't see that run's result, but
  its own `make check` and the next PR head's CI do.
- `factory metrics` since this commit shows whether tickets close faster and whether red CI after approvals stays rare.
