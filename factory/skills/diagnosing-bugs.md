---
skill: diagnosing-bugs
source: https://github.com/mattpocock/skills/blob/1fffdf0c54d934d4cde43044cdf7477ec5284dfd/skills/engineering/diagnosing-bugs/SKILL.md
commit: 1fffdf0c54d934d4cde43044cdf7477ec5284dfd
license: MIT, Copyright (c) 2026 Matt Pocock (https://github.com/mattpocock/skills/blob/1fffdf0c54d934d4cde43044cdf7477ec5284dfd/LICENSE)
adapted: 2026-12-09 for the developer on a type:bug ticket (ADR-028). Questions to the user become an escalation; the human-in-the-loop script is dropped.
---
A discipline for bugs: find the cause with evidence before changing code. Skip a phase only with
a reason you state in `summary`.

#### Redact
Never put a secret into a command, a test, a log or your output: keep credentials in the
environment and quote only the lines of an output that carry the signal.

#### 1. Build a feedback loop
This is most of the work. With a tight pass/fail signal that goes red on this bug, you will find
the cause; without one, reading code won't save you. Try, roughly in this order: a failing test
at the seam that reaches the bug; a request against the app started locally; the CLI with a
fixture input, diffed against a known-good output; a captured payload or event replayed through
the code path; a minimal harness around the one function; many random inputs for a "sometimes
wrong" bug; `git bisect run` when the bug appeared between two known commits.

Then tighten it: faster (narrow the scope, skip unrelated setup), sharper (assert the exact
symptom, not "didn't crash"), deterministic (pin time, seed randomness, isolate files and
network). For a flaky bug, aim for a high reproduction rate, not a clean repro: loop the
trigger, add stress, narrow the timing window.

The loop is ready when you can name one command you have already run that drives the real bug
path, asserts the symptom the ticket describes, gives the same verdict every run and finishes in
seconds. No such command, no hypothesis. If you can't build one here (the bug needs an
environment, data or access the sandbox doesn't have), stop and escalate: say what you tried and
what you would need.

#### 2. Reproduce and minimise
Run the loop and watch it go red. Check that it is the failure the ticket describes, not a nearby
one: the wrong bug gets the wrong fix. Then shrink the scenario one element at a time (inputs,
callers, config, data, steps), re-running after each cut, until every remaining element is needed
for the failure.

#### 3. Hypothesise
Write down three to five ranked hypotheses before testing any. Each makes a prediction: "if X is
the cause, changing Y makes the bug disappear". A hypothesis without a prediction is a guess:
sharpen it or drop it.

#### 4. Instrument
Each probe tests one prediction; change one variable at a time. Prefer a debugger or a REPL, then
targeted logs at the boundaries that tell hypotheses apart; never log everything and search. Tag
every debug line with one unique prefix such as `[DEBUG-a4f2]`, so removing them is one grep. For
a performance bug, measure a baseline first, then bisect; logs rarely help.

#### 5. Fix with a regression test
Turn the minimised repro into a failing test at a seam that exercises the real bug pattern as it
occurs at the call site. Watch it fail, fix, watch it pass, then re-run the original loop. If no
seam can reproduce the bug faithfully, a test there gives false confidence: say so in
`summary` and add a proposal for the seam, rather than a shallow test.

#### 6. Clean up before you commit
- The original loop no longer reproduces the bug.
- The regression test passes, or the missing seam is documented.
- No `[DEBUG-` line is left (grep for the prefix) and no throwaway harness is committed.
- `summary` names the hypothesis that turned out right, so the reviewer and the next debugger
  learn the cause.
