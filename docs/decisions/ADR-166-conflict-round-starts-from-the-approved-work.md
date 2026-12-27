# ADR-166 A round after a conflict starts from the approved change — amends ADR-026, ADR-099

Status: accepted (2026-12-27)

Context: an approved PR that conflicts with `main` goes back to the developer (ADR-099), who gets a clean worktree and
builds the whole change again. From 22 to 27 December 2026 that was 81 developer runs, about $97 and a median of 17 minutes
each, plus 77 reviews, about $54: 22% of what development and review cost. All 77 reviews approved.
All 87 such conflicts in the event log were merged again with git: the median PR changes 16 files, of which one conflicts,
in one place of 6 lines. 63 of the 87 had a conflict in one feature map (`docs/features/`, ADR-145).

Decision:
- When the issue's last move is the merge gate's `conflicts_with_main`, the executor prepares the worktree on today's
  `main` as always, then merges in the commit the review approved (`git merge --squash`, no commit). That commit is the
  `head_sha` of the gate's own event, and the PR's branch must still be at it.
- The developer gets a short factory note, and its prompt says to resolve the conflicts, look for what git can't see, run
  `make check` and commit. The note holds only two commits, so nothing new from the PR passes the injection gate unread.
- If anything fails, the worktree is reset and the round builds from `main` as before. If the reset fails, no model runs.
- A carried round fails its check when its commits add a conflict marker. A document with one would pass `make check`.
- Not carried: a round after a review's changes, red CI, `/answer` or `/rebuild`, whose reason may be to change the work;
  a PR that changes protected paths, which Daniel added himself and the factory may not push; and a round that has
  unfinished work (ADR-149), whose patch already holds it.

Rejected:
- Resolving without a model: in all 87 cases git had a real conflict.
- Skipping the review, or a lighter one: that weakens a brake. All 77 approvals make it worth its own decision.
- `git rebase` of the PR's commits: the same conflict can come back at each commit. The round now makes its own commits.
- Showing the conflicted files in the note: the text is the PR's, and the developer sees it with `git diff`.

Consequences:
- ADR-149 rejected starting with a patch applied, because it was half done and unchecked. This work was approved.
- No brake changes: the base is `main`'s exact commit, and the clean worktree, `make check`, secret scan, protected paths, the
  full review, CI and the limit of two rebuilds stay.
- A wrong resolution can keep code that `main` made obsolete. The review and CI are there to catch it, as before.
- The gain isn't measured. The rebuilds already wrote little (a median of 6,700 tokens out), so most of their cost is reading, and
  `make check` takes the same time. Compare cost and duration of the runs after `conflicts_with_main` ($1.11 and 17.2 minutes,
  medians) once a product has ten of them; if they don't fall, revert this.
