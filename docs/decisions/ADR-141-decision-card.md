# ADR-141 An approved PR carries a decision card

Status: accepted (2026-12-22)

Context: of 87 merged product PRs, the factory merged two by itself; the rest needed a human. The panel said why a PR was
held, but not what it changes for the product's users, what the spec didn't ask for, or what doesn't work yet. That was
in the diff (median 1139 lines, about 29% of them code) or nowhere: the review of job-radar PR 202 didn't mention
that it changed the sign-in redirect, nor that nothing read the data its page saved.

Decision:
- An approving review also fills `card`: what changes, departures from the spec, dangers, what doesn't work yet, how to
  undo it, and merge or wait. The three lists are required, so the reviewer must look; an empty list says it found nothing.
- The approval's event keeps the card. The panel shows it on the PR that waits, as text, and the review's comment has the same words.
- Facts the factory can know come from code and never from the model: the hold's cause (ADR-140), the changed lines by
  kind, the criteria count and the commit.
- The panel shows a card only for the commit the gate held. Without one it shows the sentence it had before.
- A PR with a high risk tier, an entry in a list or the advice to wait gets the full card; any other gets a few lines.
- The questions are the same for every product. Prompt, schema and panel name no product, stack or kind of screen.

Rejected:
- A separate run to write the card: it would read the same diff again.
- A page of HTML per PR: the panel never renders model HTML (ADR-052), and it reads badly on a phone.
- Letting the card decide a merge. The gate, its brakes and Jev don't read it.

Consequences: an approving review writes a few hundred more tokens. The card can still miss something, so it says what
the reviewer found, not that nothing else is there. Whether it is enough is judged on the next ten held PRs.

Trial before the merge: Sonnet, one run per PR, with this prompt and schema, the PR's text and diff and read-only access to the code.
- job-radar PR 202: it named the sign-in change, that nothing reads the saved data, and the delete without a confirmation.
- ai-factory PR 232 (a command line tool): no departures, and two dangers and one thing missing, all about metrics.
No text went over its limit. The trial ran outside the factory's sandbox, so it doesn't show how the configured models do.
