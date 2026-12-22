# ADR-133 A run a usage limit stopped is not a redone run — amends ADR-083

Status: accepted (2026-12-22)

Context: the judge filed `metric:reruns` for job-radar (#233): 80% of the window's cost went to redone
runs, above friction.yml's 60%. Its evidence was reviewer runs that stopped with "Codex error: The usage
limit has been reached", retried every few hours. ADR-083's "Runs that were redone" counted every run of
a stage after the issue's first run of that stage. So a throttled run counted as redone, it made the retry
after the pause count as redone too, and it named the next rerun "a failed run". ADR-127 already says such
a run is a pause, not a failure, but only `Spend.LastHour` and the push followed it.

Decision (amends ADR-083's redone runs):
- A run `Tick.IsThrottled` matches (outcome `needs_human` with a 429, rate, usage or quota limit error) is
  left out of the "Runs that were redone" number entirely. It is not a run of its stage, not a redone run,
  not a cause, and not in the number's sample or cost. The run after it is redone only if the stage had a
  real run before, and it takes the cause that stood before the throttled run.
- The judge's evidence for `reruns` (`Metrics.Against`) follows, so it cites no throttled run.
- There is no separate "a usage limit" cause: the panel's Models and limits box (ADR-129) already shows how
  long each provider was at its limit.
- The "Failed runs" number is unchanged; it still counts throttled runs.

Consequences: a provider out of quota neither raises nor lowers the redone-runs share, and the judge no
longer files reruns friction for an outage. Redone runs after real failures, crashes and missing output
still count as before.
