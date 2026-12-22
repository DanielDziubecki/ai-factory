# ADR-143 An idea's planner and critic read the latest round, not every round — amends ADR-061

Status: accepted (2026-12-22)

Context: the idea planner and the plan critic got every comment of the idea. Each round adds a whole plan (up to 36k
characters) and a critique, so the thread grows with every round. The plan critic's comments averaged 384k characters
a run from 15 to 22 December, and job-radar's idea 57 alone (88 comments, 966k characters) took about 7% of the factory's use.
Nearly all of it was plans and critiques that a later round had replaced. ADR-031 fixed the same thing for the developer.

Decision:
- `PlanThread` leaves out the factory's own superseded comments: every plan but the latest, and every critique but the
  latest. The critic also gets the plan before the latest, because from the second round its prompt has it judge only what
  the round changed.
- Everything else stays, whatever its age: Daniel's answers, picks and panel decisions, the planner's questions, remarks,
  and comments by others, which the injection gate still reads.
- A plan or critique counts only from an account with write access, by its heading and its stage's footer. A forged one
  replaces nothing.
- Both prompts say what is left out, and the planner's says that an old decision still holds.

Rejected: a summary of the earlier rounds by a model. It is another run, and it can drop the one decision that matters.

Consequences:
- A round's input stops growing with the number of rounds; only decisions add to it.
- The planner can propose again something an old critique rejected, if no decision of Daniel's records it. The critic
  catches it as it did the first time. If plan rounds per idea go up in `factory metrics`, look here first.
