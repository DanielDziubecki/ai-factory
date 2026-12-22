# ADR-137 With ChatGPT and Qwen at their limits, Sonnet reviews what Opus wrote — amends ADR-004, ADR-030, ADR-085, ADR-107

Status: accepted (2026-12-22), Daniel's decision

Context: a review counts only when another provider than the PR's author gave it (ADR-030, ADR-085, ADR-100). On
2026-12-21 ChatGPT and Qwen both reached their usage limits. Five job-radar PRs that Claude had written, all with green
CI, waited for a reviewer and held every development place. When the run started on Qwen it never reached Claude at
all: Qwen has no fallback, and the author stays out of the pool. Daniel's Claude subscription is the largest of the
three, so they chose to let Claude review there, on another model than the one that wrote the code.

Decision:
- A role in models.yml may name `author_model`: a model per provider, for judging work that provider wrote. The
  reviewer has `{claude: claude-sonnet-5}`; the developer writes on Opus.
- It is the last choice: every other provider in the role's pool and fallbacks is tried first, in every run. Each of them
  must be at its limit or not logged in.
- That approval counts: it carries no `fallback_from`, so the merge gate takes it. The run's own event keeps
  `fallback_from` and the model, so the metrics can tell these reviews apart. Every other brake stays: green CI, the
  risk rules, protected paths and Jev.
- models.yml doesn't load when `author_model` is the model that writes on that provider.
- The reviewer's prompt says when to stop: one pass over the files, no rereading, then the answer. It holds for every
  model.
- A provider without `author_model` keeps ADR-085 and ADR-094: its own model may review, but that doesn't count.

Measured on the reviewer's answer key with the MVP's rules (2026-12-22):
- Without the stopping rule Sonnet was still rereading single lines after 13 minutes and gave no verdict; the stage's
  limit is 15. With it, 6 of 8 runs answered in 0.3 to 3.2 minutes. The other two were still looping when they were
  stopped after 6 and 7 minutes, both on the larger PR.
- Sonnet rightly approved the PR of job-radar #131 (2 of 2). It also approved PR 27 of job-radar (2 of 2, and one more
  run), which should go back. That case doesn't tell the models apart here: Opus and Qwen approved it under the MVP's
  rules on 2026-12-20, and ChatGPT did on 2026-12-16. No case showed Sonnet catching a defect.

Rejected:
- Sonnet as an ordinary member of the pool. A different provider is the more independent reviewer, so it stays first.
- Opus reviewing Opus. The same model is likelier to miss what it missed while writing.

Consequences: some Sonnet reviews will run into the 15-minute limit. The tick runs such a stage once more (ADR-053),
and a second one in a row goes to Daniel. A limit on ChatGPT and Qwen no longer stops merges. Two models of one family can share blind spots, so a
review at the limits is weaker than an independent one. Removing `author_model` restores the old rule.
