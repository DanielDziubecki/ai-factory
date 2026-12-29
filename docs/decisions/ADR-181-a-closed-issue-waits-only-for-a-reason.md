# ADR-181 A closed issue waits for Daniel only while a ticket needs it

Status: accepted (2026-12-29), amends ADR-045

Context: ADR-045 lists every issue closed in a status the work goes on from, because the tickets that depend on it could never start.
On 2026-12-29 the panel listed seven friction issues Daniel had closed on purpose.
No ticket depended on any of them, so there was nothing to decide.

Decision:
- A closed issue is listed only while an open ticket that isn't being built yet has it among its plan's dependencies. The line names those tickets.
- A wait in an issue's text doesn't count: it ends when the other issue is closed, whatever its status (ADR-079).
- A failed production rollback (ADR-062) is still listed always.

Consequence: closing an issue is enough. Nobody has to set `status:rejected` by hand afterwards.
