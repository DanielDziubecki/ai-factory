# ADR-136 Claude takes twice ChatGPT's work, and the critics and triage join its pool — amends ADR-004, ADR-116

Status: accepted (2026-12-22)

Context: on 2026-12-21 ChatGPT and Qwen reached their usage limits. Claude had written the code of five
job-radar PRs, and a reviewer never runs on its author's provider (ADR-030), so nothing could review them for about
16 hours, and they held every development place. In the last 7 days the spec critic and the plan critic used 45%
of ChatGPT's tokens and the reviewer 49%. Daniel's Claude limit was reset on 2026-12-22, and they asked for Claude to
be used more.

Decision:
- Claude's `share` in models.yml goes from 0.5 to 2.
- `triage`, `spec_critic` and `plan_critic` get `pool: [claude, codex]`. They ran only on ChatGPT, with Claude as the
  fallback at its limit.
- The reviewer's rule doesn't change: it never runs on the provider that wrote the PR.

Rejected:
- Only raising the share. Claude would write more code, which only ChatGPT and Qwen may review: more PRs would wait.
- Letting Claude review Claude's code at the limit. Daniel kept reviews independent on 2026-12-21.

Consequences: a critic can now judge a spec written by the same model family. ADR-116 already accepted that for
ChatGPT: the critic checks the spec against the issue and main, and the reviewer still checks the result independently.
Claude's weekly limit is used up faster; ADR-116 lowered the share when the week was at 71% on day 4. Lower it again if
that comes back.
