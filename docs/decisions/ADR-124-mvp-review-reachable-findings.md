# ADR-124 In an MVP, a security or data finding blocks only when real use reaches it — amends ADR-106

Status: accepted (2026-12-20)

Context: job-radar is an MVP with one user on Railway (Linux). In the day to 2026-12-20 a merged ticket
went through 2.7 review rounds on average, and each round sent back is a full developer run of 15–25
minutes; the developer took 79% of the agents' time. ADR-106's brief already made edge cases `minor`,
but it kept `blocker` for "lost or corrupted data" and "a security hole", and the reviewer filed these
under them:
- a hard link to the eval answer key, outside Linux (job-radar #131);
- a manual rollback step done wrong (#136);
- shell tracing switched on in a staging helper (#72).

Daniel asked for MVP review to block only what real use can hit.

Decision: the MVP brief adds a rule for critics and the reviewer. A security or data finding is
`blocker` or `major` only when it happens on the main path, on the product's real platform (its host and
OS), with its real use (the owner and the inputs the product reads). A finding that needs an unusual
precondition is `minor`, with the precondition named, for the beta. Such preconditions include another
OS, a crafted or aliased path or link, an attacker who already has write access to the host, an operator
who runs a manual step wrong, or a debug switch turned on. A secret that a normal run prints, logs or
sends stays a `blocker`.

`factory stage-eval` now gives the role the product's stage rules, as the tick does (ADR-117). Without
them an MVP's answer key judged production rules.

Consequences: fewer review rounds on an MVP. Hypothetical security and data risks become `minor` notes,
and a product leaving MVP (`STAGE` unset) judges them as before. The reviewer's key has a case for each
side: #131's hard-link finding must be approved, and PR 27's credentials leaking through exporter
diagnostics must still be sent back.

Correction (2026-12-22, ADR-148): PR 27 leaked no credentials. What was left were tests that didn't check the
exporter's own diagnostics for them, and an endpoint too long for a URI, so by this rule the case must be approved.
