# ADR-162 Root clears a stuck worktree, as a fallback — amends ADR-026

Status: accepted (2026-12-25)

Context: every stage that rebuilds a worktree in a product's sandbox clears the old one first with `rm -rf` as the
agent (ADR-026: every command in the sandbox runs as the agent through `runuser`). A product's own tooling can leave a
root-owned file there, for example a Playwright run in Docker writing `e2e/test-results/.last-run.json`. The agent can't
remove it, the step fails with "clearing the old worktree failed: … Permission denied" every time, and job-radar#354's
reviewer crashed 23 times in 7 days with no way out but Daniel's shell.

Decision:
- One helper, `WorktreeCleaner.ClearAsync`, clears a factory work folder for the review, main-checkout (spec stages,
  chats, ops), development, deploy smoke and eval workspaces.
- The agent's `rm -rf -- <path>` runs first, exactly as before. Only when it exits non-zero does a fixed script run as
  root in the sandbox (`ISandbox.ExecAsRootAsync`; `IncusSandbox` runs `incus exec <box> --cwd / -- timeout … <command>`,
  without `runuser`). A healthy run issues the same commands as before.
- The helper clears only a direct child of `/home/agent/work` or `/home/agent/evals` whose name matches
  `^[A-Za-z0-9._-]+$` and isn't `.` or `..`. Any other path is an `ArgumentException` before any command runs.
- The root script is fixed text; the parent and the name are its arguments, never spliced into it. It `cd`s into the
  parent, stops unless `pwd -P` is exactly that parent (a symlinked parent), and runs
  `rm -rf --one-file-system -- ./<name>`, so a symlink at the last part goes as a link and is never followed.
- When both fail, the error keeps its shape, `<what> failed: <masked stderr>`, with the root step's stderr, so
  `factory judge` fingerprints and the issue comments stay as they were.

Why root is acceptable: the executor is already root-equivalent on the VPS (ADR-017: `incus-admin`) and already runs
`incus exec <box> -- id -u agent` as root. This ADR adds one more fixed root command, and nothing a model or GitHub text
controls reaches it.

Unchanged: every other sandbox command runs as the agent through `runuser`; `UnfinishedWork.DiscardAsync` and the
designer's folder emptying still clear as the agent; how products run Docker is theirs.
