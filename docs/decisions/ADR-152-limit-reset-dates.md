# ADR-152 A provider that says when its limit resets comes last until then — amends ADR-085, ADR-107, ADR-115, ADR-129

Status: accepted (2026-12-22)

Context: on 22 December 2026 Daniel asked why the panel showed 0 Qwen runs. Every run that reached Qwen was refused with
"Your token-plan 1-month quota has been exhausted. The quota will reset at 01-20 16:00:00 UTC." The factory kept only that it
was a limit (429), asked again on every run, and showed no date. ChatGPT's refusal, as Pi passes it on, names no date.

Decision:
- When a provider refuses a run on its limit and names the reset, the run's event records it (`limit_resets`, by provider family),
  also for a provider in the middle of the fallbacks, which `fallback_from` doesn't name.
- Until the reset, that provider comes last in a role's pool and among the fallbacks. It is never left out.
- One day after its last refusal it takes its usual place again for one run, in case Daniel raised the plan. An answer ends the wait.
- The text is untrusted: only a "reset at" date in UTC counts, still ahead and at most 35 days away.
- The panel's card shows "limit until 20 Jan", and the box's heading the time too, in the reader's time zone.

Consequences:
- A role whose other providers are at their limits still ends on the one with the known reset, as before.
- A provider that names no date is asked on every run, as before. That costs about a second.
- Another wording than Qwen's needs its own pattern here.
