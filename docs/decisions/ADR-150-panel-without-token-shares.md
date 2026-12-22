# ADR-150 The panel shows no token counts — amends ADR-095, ADR-114, ADR-115, ADR-139

Status: accepted (2026-12-22)

Context: the "Models and limits" box showed each provider's share of the factory's weighted tokens as its headline. On
22 December 2026 it read Claude 100%, ChatGPT 0%, Qwen 0%, while ChatGPT and Qwen were at their limits and Claude wasn't.
The new count (ADR-139) had started that morning, and the other two had answered nothing since. Even with a full week the
number says how the factory spreads its work, not how much of a subscription is left. The factory doesn't know the plans'
limits, and Pi doesn't pass on a meter. The metrics' tokens per closed ticket and per role mixed the old and new counts.
Daniel asked for the numbers to go unless the limits were known.

The count itself is right: of 25 runs recorded since ADR-139, 24 matched the sum of their raw model calls exactly, and
the raw files of the last one couldn't be separated from another run's.

Decision:
- The panel shows no token counts or shares: not per provider, per role or per closed ticket.
- A provider's card shows what is known: runs today, the last limit hit, and the hours at its limit in the last day and week.
- The events keep `tokens_in`, `tokens_out`, `cost_usd` and `load`. The provider pools (ADR-107) and the judge's check of a
  stage against its own past (ADR-146) compare the factory's runs with each other, which needs no plan limit.
- `factory metrics` still prints tokens for whoever asks in a terminal.

Rejected:
- Reading the providers' own usage pages with the subscriptions' logins. They are undocumented, and the agents' credentials
  would get a second use.
- Asking Daniel to type in his limits. The plans don't publish them in tokens, so any number would be a guess.

Consequences:
- No brake changes. `monthly_usd` and `per_ticket_usd` still work on the cost estimate, and the panel still shows the month's.
- A provider near its limit isn't visible before it hits it. It wasn't before either; the panel only seemed to say so.
