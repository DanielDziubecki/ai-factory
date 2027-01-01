# ADR-185 A redesign starts from the designer's own earlier files — amends ADR-063

Status: accepted (2027-01-01)

Context: ADR-063 starts the designer from `main` on every round, so after `/answer` it knew its earlier design only from its comment.
In household issue 3 two redesigns in a row on 2026-12-27 rebuilt the mockup from that text.
The second was asked to change only words, and it also changed a heading's weight, the page width, the phone header's order and the CSS files.

Decision:
- The worktree is still made from today's `main`. When `factory/N-design` holds a design for the issue, its `design/issue-N/` is then put into the worktree, and nothing else of that branch.
- The files are put there untracked, so ADR-063's checks see them as the designer's new files and stay as they are. The pushed branch is still one commit on `main`.
- The branch is untrusted. Before anything is written, its listing must hold only plain files (no links) where a design has them, with the mockup inside ADR-063's count and size limits.
- The prompt tells the designer to edit these files and to keep everything the answer doesn't mention.
- After a redesign, before the checks, the executor deletes the files it writes itself (brief, tokens, screenshots) and the pages the output no longer names. The designer has no tool to delete a file, and a dropped page would reach the developer.
- When the branch is missing, can't be read or holds anything else, the run goes on from `main` as before. The log says why, and the prompt asks the designer to say in its brief that it rebuilt the design.
- When `main` already holds `design/issue-N/`, nothing is put back: the worktree has that design.

Rejected: starting the worktree from the design branch, because it may be far behind `main`; committing the earlier files first, because the checks accept only new files.
