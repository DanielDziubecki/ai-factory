---
skill: prove-it-works
source: https://github.com/addyosmani/agent-skills/blob/57d90c8b288b6d87787e6451f24af6e095ef4488/skills/test-driven-development/SKILL.md
commit: 57d90c8b288b6d87787e6451f24af6e095ef4488
license: MIT, Copyright (c) 2025 Addy Osmani (https://github.com/addyosmani/agent-skills/blob/57d90c8b288b6d87787e6451f24af6e095ef4488/LICENSE)
adapted: 2026-12-09 for the developer (ADR-028), from its Prove-It Pattern, Red Flags and Verification sections. No sub-agents, no browser tools.
---
Work is done when a command you ran shows it works, not when the code looks right. Every claim in
your output (`summary`, `tests`) rests on a test you saw fail before the change and pass after
it, and on the repository's full check passing at the end.

#### The Prove-It pattern
When the ticket reports a bug, don't start by fixing it. Start with a test that reproduces it.
1. Write a test that shows the bug, at the seam where the user meets it.
2. Run it. It must fail, and fail with the symptom the ticket describes. A failure for another
   reason (a typo, a missing import, a wrong fixture) proves nothing yet: fix the test until it
   fails for the right reason.
3. Make the fix.
4. Run the test again. It passes: the bug is fixed and guarded against coming back.
5. Run the repository's full check (`make check` or what `AGENTS.md` names) to show nothing
   else broke.

The same holds for a feature: each acceptance criterion gets a test that fails before the code
exists and passes after it. A test that passes the first time it runs may not test what you
think: check that it can fail, for example by running it before the change it covers.

#### Use the repository's own commands
Find the test and check commands in `AGENTS.md`, the Makefile or the README before running any.
Don't reach for a default command the repository doesn't use. Run a command again only after a
change that could affect its result: repeating a clean run on unchanged code adds no confidence.

#### Red flags
Stop and fix the process when you see any of these:
- Code written without a test that covers it.
- A bug fix without a reproduction test that failed before the fix.
- "All tests pass" when no test was actually run, or the run selected zero tests.
- A test skipped, disabled, loosened or deleted to make the suite pass. Never do this; escalate.
- A test that tests the framework or a library instead of the product's own code.
- A test name that doesn't say which behavior it checks.

#### Before you report the work as done
- Every new behavior has a test, and every acceptance criterion maps to one in `tests`.
- Each of those tests failed before its change and passes now; you ran both.
- A bug fix has its reproduction test.
- The full check passes, run with the repository's own command, after your last change.
- No test was skipped or disabled, and coverage didn't drop where the repository tracks it.

If a check can't pass for a reason outside the code (Docker, the network, a missing tool), the
work is not proven: escalate with the command and its error instead of reporting it done.
