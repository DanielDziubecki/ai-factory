# Feature maps

Start here when a ticket touches one of these areas. A map is one short page: what the area does, where its code and
tests are, how to prove a change works, and the traps earlier tickets fell into.

| Map | Read it when you touch |
| --- | --- |

No maps yet. The first ticket that has to search long for an area adds one.

## A map's shape

`docs/features/<area>.md`, at most 80 lines, with these sections:
- `## Role`: what the area does, in two sentences.
- `## How to get there`: the files and members to start from, one bullet each, not every file.
- `## How to verify`: the command and where the tests are, not a list of every test class.
- `## Keep in mind`: rules and traps the code doesn't show.

## Keeping maps true

Tickets are built in parallel, and two that edit the same line conflict.

- The PR that makes a line false fixes or deletes that line.
  A wrong map is worse than none.
- Leave a line that is still true alone, even when it doesn't mention your change.
- Put each sentence on its own line, and don't rewrap the others.
- Keep no list that every ticket would extend: test classes, tickets, dates.
- Add a trap only after it cost a review round.
  If a test or the code can remove the trap, do that instead.
- Link to a guide instead of copying it.
- Keep one file per area.
- Delete a map nobody needs; git keeps the history.
