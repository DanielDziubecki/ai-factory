# Stage answer keys (ADR-051)

Cases with a known right verdict for the stages that judge: the spec critic and the reviewer.
Each case is a real run's inputs, frozen, so a change to a role's prompt, skills, schema or
model is measured on the same inputs before it reaches the factory.

The cases that prove a role live in the private `ai-factory-evals` repo (`stages/`), which no
agent can read (ADR-014); this folder holds only this README. Clone that repo on the VPS next
to this one and pass its file with `--cases`.

## A case

One JSON object per line (`<role>-cases.jsonl`):

- `name`, `role`, `issue`: what the case is called, the role it is for, the issue its run was on.
- `commit`: the product commit the run's checkout was at (7–40 hex digits). The eval checks it
  out in a clone of its own in the sandbox (`~/evals/<repo>`), never the stages' clone.
- `inputs`: the run's inputs (`source`, `text`), as the prompt carried them.
- `accept`: the verdicts that count as right (`approve`, `changes`, `escalate`).
- `must_mention`: words, one of which a `changes` or `escalate` must contain somewhere in its
  output (case-insensitive), so the verdict is for the problem the case is about.
- `why`: what the case tests, and why its answer is right.

## Making one

From a run file on the VPS (`~/.local/state/factory/runs/`), with the commit the tick log names
for it (`worktree: … at main <sha>`, or the PR head in the diff input's source):

```bash
dotnet run --project src/Factory.Cli -- stage-eval --capture ~/.local/state/factory/runs/<file>.jsonl \
  --commit <sha> --accept changes --must-mention redirect,privacy --why "…" --name <name> \
  >> ~/src/ai-factory-evals/stages/spec_critic-cases.jsonl
```

## Running it

```bash
dotnet run --project src/Factory.Cli -- stage-eval --product job-radar --role spec_critic \
  --cases ~/src/ai-factory-evals/stages/spec_critic-cases.jsonl --k 3
```

`--thinking low` (or another level Pi knows) runs the key on that level without changing `models.yml` (ADR-142).

Each case runs k times with today's prompt, skills, schema and model; it passes only when every
run gives an accepted verdict (pass^k). Results:

- `MISSED`: the key wants changes and a run approved. A bad spec or PR let through. Always a blocker.
- `noise`: the key wants an approve and a run asked for changes or escalated. A round or a human wasted.
- `wrong`: another wrong verdict, or a right one about a different problem.
- `no output`: a run gave no valid output.

The runs use the role's subscription like any stage but write to their own event log
(`~/.local/state/factory/evals/events.jsonl`), so they count against no factory limit and move no
issue. A PR that changes `spec-critic.md` or `reviewer.md`, their schemas or their models shows
the key passing.

Add a case for every verdict a human had to overrule, with the run it came from.
