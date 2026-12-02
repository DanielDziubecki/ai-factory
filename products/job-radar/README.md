# Job Radar: the factory's registration

What the factory allows this product: its sandbox's repos and limits (`sandbox.env`, read by
`scripts/sandbox.sh`), and later any hosts beyond the base allowlist (`allowlist.txt`). These
stay here, not in the product repo, because agents write the product repo: a sandbox's limits
and allowlist must not be changeable by the agents working inside it.

Everything about the product itself lives in its own repos:
- `DanielDziubecki/job-radar` (public, ADR-014): the code and `docs/PRODUCT_PLAN.md`, the plan
  the factory's planner reads. Change the plan there, by PR.
- `DanielDziubecki/job-radar-evals` (private): eval sets and answer keys; no agent has access.

Created with `scripts/bootstrap-product.sh job-radar --plan <file> --agent <login>`.
