# ADR-125 A merged PR clears the attention label its issue asked Daniel with

Status: accepted (2026-12-20)

Context: on 2026-12-20 the merge gate held job-radar PRs #153 and #162 for Daniel, labelling their issues
(#115, #128) `attention:needs-human`. Once the PRs were merged, the tick moved the issues to `merged` and
then `deployed`, but the attention label stayed. The issues still looked as if they were waiting for
Daniel, though nothing was left for him to do.

Decision: when `MergeWatch` moves an issue to `merged` because its PR was merged, it also removes
`attention:needs-human` if the issue carries it. The merge answers what Daniel was asked. Nothing changes
for an issue without the label.

Consequences: what waits for Daniel shrinks as soon as a held PR is merged, by him or on his word. An
issue that needs him again after the merge (a failed deploy, for example) gets the label afresh from
the stage that finds it.
