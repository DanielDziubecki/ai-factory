# ADR-135 A later review round reads what changed since the last one, and looks for a common cause

Status: accepted (2026-12-21)

Context: review loops are the factory's biggest use of Claude tokens, and the main cause of
`rounds_out` friction (ADR-053). From the second round, the reviewer got the whole PR diff again and the
earlier `## Review:` comments, with one line asking it to check that their findings were fixed. It
couldn't see what the developer changed since the last review, so each round started over: it reread
the whole PR and found new, smaller things in code nobody touched. When a developer fixed symptoms of one
cause round after round, nothing asked the reviewer to name the cause. overment/limen (a similar
issue-to-PR setup, shared 2026-12-19) reviews in three modes: initial, re-review and convergence.

Decision:
- `ReviewRounds` reads the earlier reviews from the issue's comments. A review counts only when the
  factory's login wrote it and it has the reviewer's footer. Each review gives its verdict line and the
  commit it read (the `Reviewed … at `sha`.` line `OutputMarkdown.Review` already writes).
- The mode:
  - **initial**: no earlier review asked for changes on another commit;
  - **re-review**: the last review asked for changes on an earlier commit;
  - **convergence**: changes were asked on two or more distinct commits since the last approval.
- From re-review on, the reviewer gets two extra inputs:
  - a note from the factory (trusted) with the mode and both commits;
  - the diff from the last reviewed commit to the head, from GitHub's compare API. It is code, so the
    injection gate reads it.

  When GitHub can't give that diff (a rewritten branch), the note says so.
- reviewer.md: a re-review first checks each earlier `blocker` and `major` against that diff, then what
  the new changes could break. A new finding in untouched code blocks only as a demonstrated defect, a
  test the spec requires, or a broken `AGENTS.md` rule. Convergence also says in `summary` what the
  open findings share and whether the approach must change, and reports one cause as one finding.

Consequences:
- Later rounds read less, and stop growing new minor findings, so loops should end sooner.
- A defect in untouched code still blocks.
- review.schema.json is unchanged.
- The reviewer's answer key only has first-round cases, which the new section doesn't reach, because
  the factory adds its note only from the second round.
