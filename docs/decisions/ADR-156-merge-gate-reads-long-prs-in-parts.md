# ADR-156 The merge gate reads a long PR in parts — amends ADR-012 and ADR-035

Status: accepted (2026-12-23)

Context: the merge gate held every PR whose diff was over `jev.max_diff_chars` (200,000 characters), and every state
over `jev.max_state_chars`, unread (ADR-035). Routine job-radar MVP PRs such as #333 (214,059 diff characters) and
#335 (242,536, most of it design mockups) passed CI and the cross-model review and touched no high-risk path, yet went
to Daniel only because of this single-call limit. ADR-138 fixed the same limit for the injection gate.

Decision, in parallel with ADR-138:
- When the state (`MergeGate.State`) fits in `max_state_chars`, Jev reads it whole in one question, as before.
- Otherwise `MergeGate.Parts` builds up to 5 parts (`InjectionGate.MaxParts`) of at most `max_state_chars`. Each repeats
  everything code gathered before the diff (risk tier and reasons, checks, the review's commit, the whole
  `files (+added -deleted)` list) and the PR's title and description, then a `part k of N of the diff` line and an
  overlapping slice of the diff: each slice repeats the last 4,000 characters of the one before (`InjectionGate.PartOverlap`),
  cut by the same `InjectionGate.Slices` as ADR-138's parts.
- Every part is asked `questions.pr` (`attention` and `weakens_brake`) and read fail-closed by `MergeGate.Judge`. The first
  part that doesn't merge stops the reading and holds the PR, its reason starting with `part k of N: `. Jev unreachable
  on any part decides nothing; the next tick asks again.
- The PR merges only when every part passes. The recorded verdict is the worst part's: the record with the highest
  p(needs_human), the highest `weakens_brake` of all parts, and `fyi` when any part answered `fyi`. The reason says how
  many parts Jev read.
- A diff that needs more than 5 parts, or a PR whose own text leaves less than 8,000 characters (2 × the overlap) of
  room for the diff in a part, is held unread in `MergeGate.Brakes`. This replaces ADR-035's brake that a diff longer
  than `jev.max_diff_chars` never merges; `max_diff_chars` is still required by the config check, but no brake reads it.
- ADR-012 holds: every part is built by code from the PR's facts and its own text and diff. No model or agent
  summarizes the diff for Jev.

Rejected:
- Raising the limit. The size of one question is Jev's limit, and the next larger PR would stop the same way.
- Leaving files (design mockups, generated code) out of Jev's diff. Jev reads all of it first; a separate issue decides that.
- A summary of the diff for Jev. ADR-012 forbids it.

Consequences: a large PR costs one to four more Jev questions, and more questions mean more chances of a false hold.
`factory/config/attention.yml` is a protected path, so Daniel updates its comments by hand, to:

```yaml
  max_diff_chars: 200000               # required by the config check; the merge gate reads a longer diff in up to 5 overlapping parts (ADR-156)
  max_state_chars: 200000              # the most one question sends; a longer stage input or PR state goes in up to 5 overlapping parts, then fails closed (ADR-138, ADR-156)
```
