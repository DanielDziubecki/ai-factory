# ADR-144 The developer leaves notes for the next round — amends ADR-026, ADR-031

Status: accepted (2026-12-22)

Context: a ticket's next round (a review's findings, red CI, a failed check) starts from `main` with a new session. It
reads the spec and the review, but nothing of what the last round learned, so it searches the code again. From 15 to 22
December 56% of the developer's use went to a ticket's later sessions, and about half of a run's use came before its first edit.

Decision:
- `development.schema.json` gets an optional `notes` (at most 1500 characters): where the code that matters is, what
  didn't work, what surprised. Not what the diff or the summary says.
- The executor puts them, quoted and masked, in the issue comment it already posts when the PR opens or the checks fail.
  `DeveloperThread` (ADR-031) already hands the developer its own comments after the spec, so nothing else changes.
- The prompt has a later round start from the notes and trust the code where they differ.

Rejected:
- Continuing the old session. It carries the whole context again, and a round starts from a fresh worktree on purpose.
- Notes in the repository. They are about one ticket, and would make every PR touch a shared file.

Consequences:
- Every later round reads up to 1500 more characters per earlier round since the spec.
- A wrong note can mislead one round. The reviewer doesn't rely on it: it judges the diff.
