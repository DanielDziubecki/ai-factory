# ADR-130 A conditional schema rule that doesn't apply is not an error in the retry note

Status: accepted (2026-12-21)

Context: a Langfuse export of 2026-12-14 to 12-21 held 231 rejected answers ("invalid output"). Run
again through `SchemaValidator`, almost every rejection carried an error the answer didn't have:
- 100 refiner answers were told `/open_questions: minItems: Value should have at least 1 items`;
- 86 developer and 15 idea-planner answers were told `Required properties ["escalation"] are not present`.

Both come from the `allOf`/`if`/`then` rules of ADR-052 ("an escalation needs a brief"). The validator
evaluates the `if` to decide whether its `then` applies. When the `if` doesn't hold, the library lists
why it doesn't, and `Collect` added those lines to the errors. Nothing in them was wrong with the
answer, but the retry note (`PromptBuilder.RetryNote`) told the model to fix them. To comply, a model
could add an escalation or an open question nobody needed, which sends the ticket to Daniel.

Decision: `SchemaValidator.Collect` skips any result whose evaluation path runs through an `if`. A
`then` that applies still reports what it requires (an escalation without a brief is still an error).

Consequences: retry notes list only what the answer must fix. The real failures in the export were
almost all small overruns of a `maxLength` (median 6% over); ADR-131 handles those.
