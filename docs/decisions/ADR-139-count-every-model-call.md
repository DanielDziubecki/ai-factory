# ADR-139 A run's tokens are the sum of its model calls — amends ADR-010, ADR-107, ADR-115

Status: accepted (2026-12-22)

Context: Pi reports usage on every assistant message, each for its own model call. The factory kept only the last
message's, so a developer run of 57 calls was recorded as one. From 15 to 22 December the events held about 82M tokens
and 140 USD, while Pi's own sessions held about 1.4B and 1050 USD. A run killed at its timeout, a rejected first answer
and the calls before a fallback weren't counted at all. The gap differs by provider: Qwen had 5M tokens in the events
and 405M in the sessions, so the pools (ADR-107) took it for idle and kept giving it work.

Decision:
- An event's `tokens_in`, `tokens_out` and `cost_usd` are sums over every model call of the run: every attempt, a run
  killed at its timeout, and the calls before a fallback.
- A new field `load` puts a run's use on one scale: fresh input 1, cache write 1.25, cache read 0.1, output 5. Most of an
  agent's tokens are cache reads, which cost a tenth, so raw counts would overstate long runs.
- Pools and the panel's provider shares go by `load`. An event without one is older than this count and is left out, so
  the 7-day window starts again. Mixing both counts would make the first provider to run look overloaded for a week.
- After a fallback, `load` holds only the last provider's part, because the event names only that provider.
- The judge's cost outliers compare only events with a `load` once there are any.

Rejected:
- Correcting old events from Pi's session files. The event log is only appended to, and a week settles it.
- Raw tokens as the load. See the cache reads above.

Consequences:
- Recorded spend rises about sevenfold for the same work, so the limits stop work that much sooner. Daniel raised
  `monthly_usd` from 1000 to 5000 with this change: a month at the measured 150 USD a day is about 4500.
  `per_ticket_usd` stays at 100.
- `factory metrics` compares periods correctly only when both start after this change.
- What a provider used before its limit sent the run to a fallback is in no provider's load, so that provider's is
  slightly low.
- The weights are API price ratios. How the subscriptions really count isn't published.
- The shares in models.yml were set on the old counts and need another look.
