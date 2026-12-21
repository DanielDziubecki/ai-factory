# ADR-129 How long each provider was at its limit — amends ADR-115

Status: accepted

## Context

On 2026-12-21 Codex and Qwen were out of quota for most of the day. Reviews waited behind them, and the factory sat idle with free slots. The panel's models box (ADR-115) showed only the *last* limit hit per provider, so nobody could see how much time the limits cost, or which provider caused the waiting.

## Decision

- Each provider card shows how long the provider was at its usage or rate limit in the last 24 hours and the last 7 days.
- A wait starts at a limit hit and ends at the provider's next run that answered, or at now while none has. A limit hit is either a run that failed on that provider's limit or a fallback that left it (ADR-085).
- A run that ended on a limit counts for the provider it ran on last, after a fallback too. Before this change, `LastLimitHit` ignored the limit of a fallback provider (Qwen → Codex, both out), so Codex looked fine while it was out.
- The windows cut each wait: a wait that began 200 hours ago and never ended counts 24 hours in the day and 168 in the week.

## Consequences

The number is the factory's own view, not the provider's meter. A provider that nothing asked after a hit stays counted until something does, so the number is an upper bound when there is little work. It is computed from `events.jsonl` on each request, like the rest of the box.
