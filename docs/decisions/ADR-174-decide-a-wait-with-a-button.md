# ADR-174 Decide a wait with a button in the panel

Status: accepted (2026-12-28)

Context: most waits are settled without a word of explanation. After a plan was ready, 51 of the 64 commands
in the event log were a bare `/approve`. On a phone that still meant opening the issue in GitHub and typing
the command, or a chat turn with an agent first (ADR-054). A stage's question already comes with numbered
options and a recommended one, but only its comment on the issue had them.

Decision: a wait that can be decided without words gets its buttons on the panel's card.
- **Which waits.** The two required approvals of ADR-128 (a plan the critic approved, a finished design) get
  one Approve. A stage's own escalation gets one button per option (`/pick n`), the recommended one marked.
  Everything else keeps the commands and the chat: an answer or a rejection takes words, a loop that ran out
  has no options, and a merge stays on GitHub. A button never merges a PR.
- **The options are recorded.** The move to needs-human stores the escalation's question, options and
  recommendation in its event (`question` in event.schema.json; masked, one line, cut). Nothing is stored when
  the options can't all be shown, since a dropped one would shift the numbers, or when the model reported
  an injection. The model's schemas and prompts are unchanged.
- **The same path.** `POST /api/p/<product>/issues/<n>/decide` sits behind the page's guards, takes the
  issue's chat lock and runs the command through `CommandHandler` as `human` from the panel, like Apply. The
  "Decided in the factory panel" comment names the command and the option.
- **Only what was shown.** A press carries the id of the move that made the issue wait. The server builds the
  choices again from its events and refuses a press on an older wait or on a command that isn't one of them, so
  a page left open can't approve a redrawn design. The command and its reason are the server's, not the page's.
- **One question first.** The page asks for confirmation, because a tap is easy to make by accident and an
  approved plan opens its tickets.

Consequences: moves recorded before this have no options, so their questions show no buttons; approvals work
for them at once. An easy button invites approving unread work: the card's summary stays above the buttons and
the link to the issue below them.
