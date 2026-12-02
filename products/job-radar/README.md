# Job Radar

A personal agent that reads new IT job offers daily, ranks the few that fit, and answers
job-market questions with sources. Built by this factory.

- `PRODUCT_PLAN.md`: the plan the repo starts from. After `scripts/bootstrap-product.sh`, the
  product repo's `docs/PRODUCT_PLAN.md` is the one that counts; change it there, by PR.
- `sandbox.env`: the agents' sandbox (`scripts/sandbox.sh`).
- Repos: `DanielDziubecki/job-radar` (public, ADR-014) and `DanielDziubecki/job-radar-evals`
  (private: eval sets and answer keys; no agent has access).
- No `allowlist.txt`: job boards stay off the sandbox allowlist; agents test with recorded
  fixtures (see the plan, "How the factory builds it").
