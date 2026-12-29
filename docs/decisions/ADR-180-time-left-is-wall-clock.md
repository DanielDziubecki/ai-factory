# ADR-180 The time left is wall-clock time, with what can't be counted named

Status: accepted (2026-12-29), amends [ADR-159](ADR-159-delivery-eta-range.md)

Context: Daniel saw about 2 hours left on a product that still had a lot to do.
The estimate was replayed at 28 whole hours of household's history (2026-12-28 and 29) and compared with when the open tickets were really merged.
The likely value was never enough, and the cautious one was enough 9 times.
At 13:00 UTC on 2026-12-28 it said 0.8 to 1.3 h, and the work took 3.9 h.

Four causes:
- Time in `needs-human` was taken out, but tickets do wait for Daniel, and overnight.
- Every ticket was given the median, while the slowest of the tickets side by side decides the end.
- A ticket that had already taken longer than the median counted as 0 hours left.
- Tickets that wait for Daniel, and all that depend on them or on an issue outside the queue, were left out and shown only as a small count. Five of household's 16 tickets waited for #88, a check that takes over a week, and the panel called them "unclaimed".

Decision:
- The segments are wall-clock time, Daniel's part included.
- The queue is simulated 200 times, each ticket with times drawn from the measured samples. The range is the p50 and p75 of the rounds' ends. The generator has a fixed seed, so the same inputs still give the same numbers.
- The time left of a running ticket is drawn only from the samples longer than what it has already taken. Past every sample, it is drawn afresh.
- A ticket that waits for Daniel counts from the status it was escalated from, as if he answered now, and so does what depends on it.
- A ticket held by an open issue no lane works on (a decision, an idea, a plan not approved, an unclaimed ticket) or by a dependency cycle can't be estimated. The panel names the holding issue, and puts a `+` after the hours.
- A usage limit that resets more than 7 days from now is no note. It is how the factory works at present, not a passing slowdown.

Result on the same 28 hours: the likely value was enough 15 times and the cautious one 19 times, close to the half and the three quarters they stand for.

Known limits:
- That is one product over two days, and neighbouring hours are not independent.
- Work nobody has planned yet isn't counted, so the time grows when a new plan is approved.
- The nights are in the samples but not in the clock: an evening estimate is still too short.
