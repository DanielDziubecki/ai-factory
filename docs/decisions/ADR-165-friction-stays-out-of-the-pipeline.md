# ADR-165 Friction issues stay out of the pipeline, and a retired product is no friction — supersedes ADR-071, amends ADR-057

Status: accepted (2026-12-27)

Context: ADR-071 sent the judge's friction issues to triage, because nobody picked them up. The agents that then work
on them run in a sandbox without the event log, the run files or Langfuse, so they can't see what happened. From 25 to
27 December six of them (#288, #289, #293, #294, #295, #300) became six reports that end in "unknown", at an estimated
18 USD, and two questions to Daniel. For #300 the log answered at once: all 11 cases had used both conflict rebuilds.
The judge also rewrites an open issue's evidence, so two reviews compared a report with numbers that had changed since.

The judge reads every event of the last 7 days, those of a product that was removed too. After ADR-163 most of its
findings were about job-radar, which nobody will fix.

Decision:
- `friction.yml` gets `status: ""`: a new friction issue opens with the `friction` label only, as ADR-066 had it, and the
  tick doesn't take it. Whoever can read the event log takes it: Daniel's orchestrator session, or `factory ops`,
  which gets the evidence and the diagnoses from the executor. `status: proposed` still works.
- The judge and `factory ops` count only events of repos in `products/` and of the factory's own repo. An event without
  a repo is the factory's own and counts. When a registration doesn't load, every event counts, so a typo hides nothing.
- The failure-rate breaker counts all products together, so its replay still does. An episode counts only when the
  registered products' events alone trip the rule too: a retired product's failures make no episode, and leaving out
  its good runs invents none.

Rejected:
- The event log in the sandbox: it holds every product's data, and a model with untrusted input would read it.
- Attaching more evidence to the issue: this repo is public, and which evidence is needed is known only while looking.

Unchanged: the thresholds, the detectors, the daily cap, the brakes, and what `factory ops` may change.

Consequences: a friction issue waits until someone looks, which is why ADR-071 was made. The daily summary and the
panel still list them. An issue already in the pipeline keeps its status. An open issue whose events are all a retired
product's gets no more updates and is closed by hand.
