# ADR-131 A model's text may run a quarter over its maxLength

Status: accepted (2026-12-21)

Context: Daniel exported the 231 answers Langfuse marked "invalid output" between 2026-12-14 and
12-21. Validated again (after ADR-130 dropped the false `if` errors), 226 of them could be classified:
- 194 had only text up to 25% over a `maxLength` (median overshoot 6%);
- 21 had text more than 25% over;
- 11 had something else wrong (a wrong type, a missing field, a bad design token).

Most of the overruns were refiner assumptions (limit 400), developer summaries (limit 3000) and test
names (limit 300). Each rejection made `StageRunner` run the whole stage again: the full prompt, the
tools, the repo read. On Opus, a second run cost about a minute and $0.13. The answers were right; they
were a few characters long. Models can't count characters. ADR-069's lengths in the retry note already
showed that a stricter target alone doesn't fix this.

Decision:
- `SchemaValidator.ValidateAnswer` passes a `maxLength` error when the text is at most
  `LengthSlackPercent` (25) percent over the limit.
- When every leaf error was such an overrun, the answer is valid. Otherwise the retry note lists only
  the errors past the slack.
- Only model answers use it: `StageRunner` and the chat, idea, inbox and brief turns. `Validate`, which
  the factory's own records and the schema tests use, stays exact.
- The schemas and prompts keep their limits, so models still aim below them.

Consequences:
- About 85% of the week's rejections would have passed at the first attempt.
- Text that reaches Daniel can be a quarter longer than the schema says. A `brief` is still cut to
  `HumanBrief.Max` where the code shows it (ADR-052).
- A text more than a quarter over is still rejected, with the same retry note as before.
