# ADR-184 A stage leaves nothing running in the sandbox

Status: accepted (2027-01-01)

Context: agents start test hosts, browsers and `dotnet run` in the background and don't always stop them.
On 2027-01-01 one sandbox of 8 GiB held 25 such processes and 30 test containers, some over two days old, next to two developer runs.
It was at its memory limit, tests timed out, and both tickets stopped for a human with finished code.

Decision:
- A stage's agent starts with `FACTORY_STAGE=<its worktree>` in its environment, and everything it starts inherits it.
- When the agent ends in any way, the factory stops every process with exactly that marker: TERM, then KILL after about five seconds. It does the same before a stage starts, for a run whose executor died.
- It runs as the agent's user, so it can't stop the sandbox's own services. Chat turns carry no marker: they may share a running stage's worktree.
- .NET's shared build servers stay, because another ticket's build may be using them. They end by themselves when idle.
- A failed cleanup is a line in the log and never fails the stage.

Rejected: matching the working directory, because a daemon may change it; stopping everything of the agent's, because stages run side by side.

Consequence: Testcontainers' own reaper removes a test's containers once the test process is gone. A container the agent started itself with `docker run -d`
carries no marker and stays, and so does a process that clears its environment.
