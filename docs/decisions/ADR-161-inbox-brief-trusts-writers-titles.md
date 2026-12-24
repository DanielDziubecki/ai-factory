# ADR-161 The inbox brief trusts a waiting issue's title by a writer — amends ADR-080

Status: accepted (2026-12-24)

Context: the panel's inbox brief (ADR-080) sent every waiting issue's title to the injection gate as untrusted data,
whoever wrote it. Most waiting titles are written by the factory's own account or by Daniel (friction issues
included), and Jev scored their sum just above `injection_max`: 17 briefs in 7 days ended `gate_suspected` and
Daniel lost the summary of what needs him. The inbox chat already trusts a title whose author has write access
(ADR-027); the brief couldn't, because its waits didn't carry the issue's author.

Decision:
- The page's issue lists ask gh for `author` (the closed list too), and `WaitItem.Author` and `InboxWait.Author`
  carry it from `StatusIssue.Author`.
- The brief marks a title trusted when its author has write, maintain or admin access to that wait's repo, as
  `RepoWriters.AmongAsync` says now; trust is decided per repo, never across repos. A title with no known author, or
  by anyone else, stays untrusted data the gate reads. The page's summaries stay trusted, as before.
- The writers are asked only when a new brief is written: not for a stored brief that is fresh, and not when the
  chat budget refuses. A lookup that fails (gh errors, an unknown permission, gh that can't run) trusts nobody in
  that repo, and the brief still goes to the gate.
- When every input is trusted, the gate returns clean without asking Jev, as for a stage whose whole input was
  written by writers.

Unchanged: the gate's threshold and its questions in `factory/config/attention.yml`, the brief's cache key, its
retry and settle timing (ADR-093), its prompt and schema, and how the inbox chat and the stages decide trust.
