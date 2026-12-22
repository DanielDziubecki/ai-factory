# ADR-138 The injection gate reads a long input in parts — amends ADR-024

Status: accepted (2026-12-22)

Context: the gate refused any stage input over `jev.max_state_chars` (200,000 characters) unread. On 2026-12-22 the
reviews of job-radar PRs 203 and 204 came to about 207,000 characters, most of it the diff. The gate stopped both, and
transitions.yml had no move from in-review for that, so the stage crashed each time the tick tried it, and nothing told
Daniel why.

Decision:
- A longer input goes to Jev in parts of at most `max_state_chars`, each repeating the last 4,000 characters of the one
  before, so text cut at a boundary is read whole once. Every part is asked the same question.
- One suspected part, or one Jev can't answer, stops the stage as before.
- An input that needs more than 5 parts (about 980,000 characters) is still suspected unread.
- in-review gets the missing move to needs-human on `injection_suspected`, as the other stages have.

Rejected:
- Raising the limit. The size of one question is Jev's limit, and the next larger PR would stop the same way.
- Leaving out the end of the diff. Jev must see everything the model sees.

Consequences: a large PR costs one to four more Jev questions. More questions also mean more chances of a false alarm.
