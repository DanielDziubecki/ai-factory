# ADR-167 The judge counts only the runs the factory redid itself — amends ADR-083, ADR-084

Status: accepted (2026-12-28)

Context: the judge files `metric:reruns` when over 60% of a product's cost went to runs of a stage after the issue's first.
It did so six times from 19 to 28 December (#148, #150, #220, #233, #234, #310). The last, #310, said 97% for household on 2 issues: 77% was
new versions of a design and a plan that Daniel had asked for, 19% one crash, 2% a normal spec round. For job-radar on 21
December, at 81%, his answers were 31%.

The cause of a run was also wrong at times: a conflict with `main` or failed checks had no name, so the run after them kept the
last one, often "your answer".

Decision:
- For its limit the judge leaves out runs that followed a human's command. They stay in the whole cost. An answer the factory
  took itself (ADR-112) is not a human's, and gets its own name.
- The sample for this limit is issues, not runs. `min_sample` (10) was met by 16 runs on 2 issues.
- A run after a conflict with `main`, red CI at the merge gate or the executor's failed checks is named by that.
- The panel and `factory metrics` still show every redone run, with the corrected causes.

Rejected:
- A higher limit: it would hide the factory's own waste as well.
- Turning the limit off: a product that keeps redoing its own work should be found.

Unchanged: the 60%, the other limits and detectors, the daily cap and every brake. How often Daniel is asked has its own limit
(`needs_you_above`), and long critic loops have theirs (`loop_rounds_at_least`), on any number of issues.

Consequences: a product with fewer than 10 active issues in 7 days gets no finding of this kind. Replayed on the event log, none
of the six findings would have been filed. Work Daniel asks for because the first result was poor no longer counts here; it shows in the
panel's causes.
