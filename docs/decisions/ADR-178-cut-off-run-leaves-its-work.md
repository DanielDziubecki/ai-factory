# ADR-178 Any developer run that is cut off leaves its work to the next — amends ADR-149

Status: accepted (2026-12-29)

Context: ADR-149 keeps a developer run's changes only when it hits its time limit. On 29 December 2026 the VPS was restarted
while three developer stages ran, and none of them had hit that limit:
- two lost their model's provider when the network went down
- the third had finished, with three commits, and the sandbox stopped during the factory's own checks

All three left their changes in the worktree, which the next run clears. They were rescued by hand. A run whose process dies
with the VPS records nothing at all, so saving at the end of a run can't cover it.

Decision:
- Right before the model starts, the executor leaves a mark in the worktree's git directory: the commit the run started
  from and the tree it began with. The mark goes when the run's end is recorded: the checks gave a verdict, or the
  developer asked a question.
- A run that gives no output, for any reason, has its work saved at once, as ADR-149 does it.
- A developer or spec stage first looks for a mark in the worktree it is about to clear, and saves that work too. If
  saving fails because the sandbox is stopping, the mark stays and the next stage tries again.
- The saved work of an earlier run is dropped only after the checks gave their verdict, not when the model says it is done.
- A run that is cut off early no longer replaces an earlier run's patch: that one stays beside it as `earlier-N.patch`.
- A worktree that still is what the run began with holds no work. Otherwise a conflict round (ADR-166) that met a usage
  limit would hand on the merge's conflict markers, and the next run wouldn't get the merge itself.

Rejected:
- Only saving in more cases at the end of a run: it misses a restart, a kill and a crash in the checks.
- Saving whatever is in the worktree, without a mark: a reviewer's or a spec stage's worktree would look like work.
- Moving the old worktree aside instead of a patch: it keeps build output, and nothing would remove it.

Consequences:
- As in ADR-149, the work is untrusted input that passes the injection gate, the next run starts clean from `main`, and every
  check on its commits holds. The agent can write the mark, so only two full hashes are taken from it, as arguments.
- A usage limit now also hands work on, so more runs read up to about 46,000 characters more.
- A run Daniel stops from the panel hands its work on too. If it went the wrong way, his answer on the issue wins over it.
- Work whose checks failed is still dropped, as before, also when they failed only because the network was down.
