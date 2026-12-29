# ADR-175 A plan ticket can wait for an issue outside its plan — amends ADR-022, ADR-056, ADR-079, ADR-091, ADR-155

Status: accepted (2026-12-29)

Context: a plan's `depends_on` takes only the plan's own ticket keys. When an idea said it depends on issues of
another plan, the planner could only write that in the assumptions. The created ticket said "Depends on: nothing",
so the developer started before the code it needed was on `main`, escalated, and the ticket stood overnight.
ADR-079's `Waits for: #N` line in an issue body already holds an issue, but nothing wrote it for a plan's ticket.

Decision:
- A plan ticket has an optional `waits_for`: the numbers of existing issues outside the plan whose code it needs.
  A plan without the field, such as one recorded earlier, waits for nothing. Anything but a list of whole numbers
  from 1 to 999999999 makes the plan unbuildable, like a bad `depends_on`.
- The numbers are model output, so `/approve` reads each from GitHub before it creates anything. It refuses the
  plan, naming the ticket and the number, when one isn't an issue of the same repository (missing, transferred or a
  pull request), is the plan's own issue, or is an open idea without tickets yet. A ticket can't name itself: its
  number doesn't exist when the check runs, and the readers of the line ignore an issue's own number. An approval
  that continues a half-built plan isn't checked again, so it can always finish.
- `/approve` writes one `Waits for: #N` line per number, and lists them under "Depends on". An idea or plan issue
  closes on its own `/approve`, before any of its code merges, so the tickets it created are written instead of it.
- The wait holds every stage, the spec stages too. ADR-091 lets a spec run one level ahead because the refiner gets
  the plan's milestone, which says what the dependency will deliver. It gets nothing like that about an issue of
  another plan, so its spec would guess. `depends_on` keeps ADR-091 and ADR-155 as they are.
- The scheduler keeps an issue with an unmet ADR-079 wait in `planned` or `ready`. Moved on, it would hold a WIP slot
  while no stage may run on it, and enough of them would keep out the very issue they wait for. The line is read from
  the issue, so removing it there ends the wait. As in ADR-079, issue text can only make an issue wait.
- The planners' prompts say when to use the field. The plan critic flags a prerequisite named only in prose as
  `major`, for an MVP too.

Rejected:
- Holding only the developer: the same line would mean two things, depending on who wrote it.
- Accepting issue numbers in `depends_on`: keys and numbers have different rules, and old plans must keep parsing.
- Finding issue numbers in the assumptions by pattern: most issues a plan mentions are related, not needed.

Consequences:
- A ticket with such a wait gets its spec only after the other issue merges, so it starts later than one whose
  dependency is in its own plan.
- `/approve` makes one GitHub read per number. If a read fails, nothing is created and `/approve` can be given again.
- The planner doesn't see whether an issue has merged. It lists it anyway: a finished one holds nothing.
