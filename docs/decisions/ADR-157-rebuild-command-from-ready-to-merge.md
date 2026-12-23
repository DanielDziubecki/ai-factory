# ADR-157 /rebuild sends a held PR back from ready-to-merge — extends ADR-099

Status: accepted (2026-12-23)

Context: under parallel development a healthy PR can use both of its automatic conflict rebuilds
(`MergeGate.ConflictRebuilds`, ADR-099) only because sibling PRs keep merging onto main. The merge gate then holds it
in `status:ready-to-merge` with `attention:needs-human`. Daniel had no command to send it back: every command needed
`status:needs-human`, `transitions.yml` had no human move out of `ready-to-merge`, and removing the attention label
didn't help, because `EventReader.OutcomesSinceHuman` reset only at an event leaving needs-human, so the gate still
counted two rebuilds and held the PR again. He swapped the labels by hand.

Decision:
- A new comment command, `/rebuild [guidance]` (`CommandKind.Rebuild`, outcome `rebuild`). The guidance is optional,
  limited to `CommandParser.MaxArgumentLength` like any argument, and read by the developer like an `/answer`
  (`DeveloperThread`); it never goes into the event log.
- It is the one command that acts outside needs-human, and only on an issue whose single status is
  `status:ready-to-merge`. It moves it to `status:in-dev` by the row
  `{from: ready-to-merge, to: in-dev, by: human, on: rebuild}` and removes `attention:needs-human` in the same
  `gh issue edit` when the issue carries it. Without that row in `transitions.yml` it is refused (fail closed).
  `/approve`, `/reject`, `/answer` and `/pick` still need `status:needs-human`; `/rebuild` from any other status is
  refused.
- It logs the usual `command` event (outcome `rebuild`, `ready-to-merge` → `in-dev`), and `OutcomesSinceHuman` treats
  that event as a reset, as it does an event leaving needs-human. So after a `/rebuild` the PR has a fresh budget of
  conflict rebuilds, and the other counts read through it (the CI send-backs of ADR-151, `IssueStage.RetryOnce`) start
  again too: a `/rebuild` is Daniel's explicit decision. The review-round count (`MovesSinceHuman`) does not reset.
- The metrics name a run after it "your /rebuild", not "your answer".
- The panel doesn't offer `/rebuild`; it works as a comment on the issue or on its PR (ADR-039).

Rejected:
- Removing the attention label as the signal: it is a display label, and the factory's own count would still hold the PR.
- Raising `ConflictRebuilds`: that loosens Daniel's brake for every PR, not just the one he looked at.

Consequences: `factory/config/transitions.yml` and both copies of `factory-commands.yml` are protected paths, so
Daniel adds by hand, in one commit:

```yaml
  - {from: ready-to-merge, to: in-dev, by: human, on: rebuild}   # Daniel's /rebuild: built again on main, rebuild count reset (ADR-157)
```

under the human decisions in `transitions.yml` (its remark "a command acts on nothing else" now has this one
exception), and as the first line of `.github/workflows/factory-commands.yml` and of
`templates/product-repo/.github/workflows/factory-commands.yml`:

```yaml
# Human decisions as issue comments: /approve, /reject <reason>, /answer <text>, /pick <n>, /rebuild [guidance]
```

Until the row lands, `/rebuild` is refused with the transitions.yml reason. Bounded extra automatic rebuilds when main
advanced and the PR's head changed (a hard cap of 4) are a follow-up with their own ADR.
