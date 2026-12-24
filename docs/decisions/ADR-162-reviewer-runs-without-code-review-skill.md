# ADR-162 The reviewer runs without the `code-review` skill — amends ADR-028

Status: accepted (2026-12-24)

Context: ADR-028 listed `code-review` (Matt Pocock's skill) in the reviewer's first set. ADR-030 built the stage without
it. The skill's main idea, the spec and the standards as two separate axes, is already in `factory/prompts/reviewer.md`
and `review.schema.json`; what it would add is mostly a list of common code smells. ADR-028 asks for a run on the same
input before and after a skill change.

Measured: `factory stage-eval --role reviewer --k 3` over five real job-radar PRs with known verdicts, an adapted skill
of 517 words, the same commit of this repository, `claude-sonnet-5` fixed in both runs. That is the model that reviews
while the other subscriptions are out of usage.

| Case | Right verdict | Without: right runs | With: right runs |
| --- | --- | --- | --- |
| pr162-missing-period | changes | 3 of 3 | 2 of 3 |
| pr161-r1-echoes-overlong | changes | 1 of 3 | 1 of 3 |
| pr161-edit-looks-like-add | changes | 0 of 3 | 0 of 3 |
| pr27-r3 | approve | 3 of 3 | 2 of 3 (one run gave no valid output) |
| pr160-hardlinks | approve | 3 of 3 | 3 of 3 |
| Cases passed (every run right) | | 3 of 5 | 1 of 5 |

Decision: the reviewer gets no `code-review` skill. It caught neither of the two missed cases, and nothing got better.

Limits: five cases and three runs show a large effect only. The drop from 3 to 1 is two single runs, so it does not
prove that the skill does harm. Only Sonnet was measured, not the reviewer's usual model.

Unchanged: the reviewer's prompt, schema and model, and the other skills of ADR-028. `blast-radius` for `risk:high` and
`to-tickets` for the planner stay open there; each needs its own before and after run.
