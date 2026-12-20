# ADR-122 The panel shows how each provider's code fares — amends ADR-115

Status: accepted (2026-12-20)

Context: Daniel asked how good Qwen's work is, now that ADR-107 spreads development over Claude, Codex
and Qwen. The answer took a hand-written script over `events.jsonl`. The "Models and limits" box (ADR-115)
also read as a wall of text: roles as one long line, a limit badge that didn't sit with the name, and fixed
settings mixed in with meters.

Decision: `ModelsLimits.Build` adds a `DeveloperQuality` for each provider from the last 7 days:
- developer runs and how many ended with a result (`outcome: done`);
- reviews that followed one of its results, counted by the reviewer's move of the issue, and how many moved
  it back to `in-dev` (sent back);
- the mean developer run time.

A review counts for the family of the issue's last developer result. A provider with no developer run in
the window has none.

The box becomes one card per provider (load, limit state, its developer quality, roles as chips with
their own model), tiles for the limits that have a meter, and a compact settings grid with the
budgets.yml key on hover.

Consequences: the comparison between models is on screen and stays current. "Sent back" depends on the
reviewer's strictness and on which tickets a provider got, so it is a signal to watch, not a ranking.
