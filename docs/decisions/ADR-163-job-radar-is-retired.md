# ADR-163 job-radar is retired; factory-ops borrows factory-self's sandbox — amends ADR-051, ADR-057, ADR-063

Status: accepted (2026-12-27)

Context: job-radar, the first product, is finished. Its registration still gave it a place in the tick, the merge
gate and the allowlist every sandbox shares, and its sandbox holds about 23 GB. Three things of the factory's own
hung on it: factory-ops borrowed its sandbox, the judging stages' answer keys ran against its repo, and its allowlist
carried Awwwards' hosts for the UX designer stage.

Decision:
- `products/job-radar/` is removed, and job-radar leaves `auto_merge.products`. Its GitHub repos, the event log and
  the documents, prompts and evals that name it as an example or as history stay.
- `ops.sandbox` is `factory-self`: it has the harness and its logins, and already holds the public clone factory-ops
  reads. The issue lock keeps `factory ops` and a stage off the same issue, and so off the same worktree.
- ADR-057's guarantee is unchanged: factory-ops' PRs go to `auto_merge.factory_repo`, which the merge gate holds
  whatever a product says. A test used to add that the borrowed sandbox's product has another main repo. It was
  written before the factory's repo was a product (ADR-066) and can't hold with this sandbox. In its place, the test
  asks that no product registered for that repo is one the gate may merge for.
- `ops.eval_product` is `factory-self`. Every case in the private keys is a job-radar commit, so until a key has
  cases from a registered product, a proposal that changes a judging role can't pass one: `stage-eval` stops at the
  missing commit and the PR stays a draft (fail closed). Daniel judges such a change himself.
- Awwwards' two hosts move to `products/household/allowlist.txt`. Railway's staging host is dropped.
- `products/README.md` carries the example `deploy.yml`, which a test loads. The tests that keep product names out of
  `src/` and the review card still refuse job-radar's.

Consequences: no registered product deploys, so the deploy step does nothing until one adds a `deploy.yml`. The
judging roles have no working answer key until new cases exist.
