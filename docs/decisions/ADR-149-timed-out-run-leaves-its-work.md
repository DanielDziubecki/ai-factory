# ADR-149 A developer run stopped at its time limit leaves its work to the next — amends ADR-026, ADR-144

Status: accepted (2026-12-22)

Context: a developer run that hits `timeouts_minutes.develop` gives no output, so no notes (ADR-144), and the next run
clears its worktree. An hour of work is gone and the next run reads the same code again. Up to 22 December 2026 this
happened in 5 of 302 developer runs, on 4 tickets. On 3 of them the automatic retry (ADR-053) finished; on the fourth it
timed out too. There the first run only read and thought, for 55 turns, and changed no file; the second first wrote after
three quarters of its time. The prompt never said that there is a limit. So a saved diff alone would not have helped.

Decision:
- The prompt states the limit, filled in from `budgets.yml`. It asks for the first file within a quarter of the time, and for
  short notes in the worktree's git directory (`notes.md`), where no commit and no clean check sees them.
- When a developer run times out, the executor saves its changes since the start (committed or not, ignored files left out) as
  a patch, with the notes, in `~/work/<repo>-<N>.unfinished/` in the sandbox.
- The next run still starts from a clean worktree on `main`. It gets the notes and the first 40,000 characters of the patch
  as an untrusted input, which the injection gate reads, and applies what it wants from the file itself.
- The work is dropped when a run finishes, or when the gate stops the ticket: Daniel can't edit it, so it could stop every later run.
- The one automatic retry stays: it finished 3 of 4 tickets, and now it starts from more than nothing.
- The message to Daniel after a timeout says the ticket may be too big, not that the answer's format was broken.

Rejected:
- Only the prompt: a run that does hit the limit would still lose everything.
- Starting the next run in the old worktree, or with the patch applied: half-done files would get into commits unnoticed, `main`
  may have moved, and a wrong start would be hard to leave.
- Pushing the unfinished work to a branch: nothing unchecked leaves the sandbox (ADR-026).
- No retry after a timeout, or a longer limit: the first gives up tickets that finish today, the second weakens a brake.

Consequences:
- No brake changes: the limit, the budgets, the clean worktree, the commit, `make check`, the secret scan and the protected
  paths hold for the next run's commits, whatever they came from.
- The next run reads up to about 46,000 characters more, only after a timeout. A wrong start can mislead it.
- The gate doesn't read a patch past the cut. The next run can, as it can read any file in its sandbox.
- Writing earlier may mean more rework on a ticket that needed the reading. `factory metrics` since this commit shows whether
  timeouts fall and review rounds don't rise.
- Runs that end another way without output (a crash, a usage limit) still lose their work.
