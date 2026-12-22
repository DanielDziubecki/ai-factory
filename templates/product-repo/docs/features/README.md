# Feature maps

Start here when a ticket touches one of these areas. A map is one short page: what the area does, where its code and
tests are, how to prove a change works, and the traps earlier tickets fell into.

| Map | Read it when you touch |
| --- | --- |

No maps yet. The first ticket that has to search long for an area adds one.

## A map's shape

`docs/features/<area>.md`, at most 45 lines, with these sections:
- `## Role`: what the area does, in two sentences.
- `## How to get there`: the files and members that matter.
- `## How to verify`: the tests that prove a change here.
- `## Keep in mind`: rules and traps the code doesn't show.

## Keeping maps true

- The PR that makes a line false fixes or deletes that line. A wrong map is worse than none.
- Add a trap only after it cost a review round. If a test or the code can remove the trap, do that instead.
- Link to a guide instead of copying it. One file per area, so tickets rarely conflict.
- Delete a map nobody needs; git keeps the history.
