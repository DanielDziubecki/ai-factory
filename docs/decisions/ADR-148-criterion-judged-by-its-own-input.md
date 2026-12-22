# ADR-148 The reviewer judges a criterion by its own input, on every path — corrects ADR-124

Status: accepted (2026-12-22)

Context: the reviewer approved two job-radar changes that broke an acceptance criterion, each with green tests:
- PR 162: a salary floor without a period had to be rejected. An omitted period was read as an hourly rate. The test
  passed an undefined value instead of leaving the period out, so the criterion looked met.
- PR 161, round 1: a rejected save must never echo an overlong value. The code cleared only the field of the first
  problem it found, so an unknown kind with an overlong title sent the title back. One run saw this and called it `minor`.

Decision, in `reviewer.md`:
- The PR's text and the tests' names are claims. Before `met`, the reviewer follows the exact input the criterion
  describes through the code.
- A criterion that says never, always, every, only or exactly is checked on every path its named inputs reach, also with
  two of them wrong at once. Its `evidence` names those paths.
- An input the criterion names that breaks its words makes it `not_met` and a `major` finding, in an MVP too: the spec
  decided that the case counts. An input it doesn't name stays an edge case, so ADR-124 still holds.
- Before the verdict the reviewer compares its `minor` findings with the criteria once more.

`factory stage-eval` fetches a case's commit by its full SHA when a later push replaced it, so a key can hold an
early round of a PR.

Correction to ADR-124: PR 27 leaked no credentials. What was left were missing test checks and an endpoint too long for
a URI, so its case now expects an approval.

Results on the answer key, as right verdicts per run:

| Case | Expected | main | first wording | final |
| --- | --- | --- | --- | --- |
| PR 162, missing period | changes | 0/3 | 2/3 | 3/3 |
| PR 161 round 1, overlong value | changes | 0/3 | 0/3 | 3/3 |
| PR 27 round 3 | approve | not run | 3/3 | 3/3 |
| PR 160, hard links | approve | not run | 3/3 | 3/3 |

Consequences:
- Changes that break the spec go back once more instead of being merged. A criterion worded too widely now costs a round.
- A review writes more: about 7,100 output tokens on average over the four cases, against 5,400 with the first wording.
- The key is small and the wording was tuned on its two `changes` cases, so it doesn't show how the prompt does on new PRs.
- Every run was judged by claude-opus-5-5, because Codex and Qwen were at their limits. Codex, the role's first choice,
  still has to run the key.
