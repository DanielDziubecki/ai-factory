# ADR-127 A run a usage limit stopped is not a failure: no breaker count, no push

Status: accepted (2026-12-21)

Context: on 2026-12-21 between 00:25 and 00:48, Qwen and then Codex ran out of quota. Each reviewer run
on Qwen fell back to Codex (ADR-085), which stopped with "The usage limit has been reached". Four runs
ended `needs_human` with that error.
- `factory stage` already left their issues in `in-review` for the tick to retry after the pause
  (ADR-038, ADR-046). But it still sent Daniel a "reviewer needs you" push, though nothing waited for
  him.
- `Spend.LastHour` counted the four as failed issues. That put 5 of 21 runs over the
  `stage_failure_rate_1h` limit, and the breaker stopped the whole factory until the rate dropped. This
  was the second breaker stop caused by quota alone (ADR-120 was the first).

Decision:
- `Spend.LastHour` no longer counts a run `Tick.IsThrottled` matches (429, rate, usage or quota limit)
  as a failure. It still counts as a run.
- `factory stage` sends no push for such a run. It logs that the tick retries it after the pause.

The per-provider pause and backoff (ADR-038, ADR-107) remain what slows the factory down when a
provider is out of quota.

Consequences: quota running out no longer stops other providers' work or wakes Daniel. A provider
whose quota stays out keeps its runs waiting. The panel's Models and limits box shows that, as it did
before.
