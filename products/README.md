# Products

One folder per product the factory builds: its **registration**, meaning what the factory allows
it (sandbox limits, extra hosts). The product itself, its code and its `docs/PRODUCT_PLAN.md`,
lives in its own repo; agents write that repo, so these settings stay here, out of their reach. The folder's name is the product's sandbox name:
lowercase letters, digits and `-`. Everything here is `risk:high` (it decides what a sandbox may
reach), so it changes only by PR with your approval.

`factory product add <product> --repo <owner>/<repo> --apply` writes the folder for you, after it
checked the repo with the factory's GitHub account and set the labels (ADR-060, docs/SETUP.md §7).
The tick and the panel run every product registered here: one whose `sandbox.env` doesn't load is left
out and said in the tick's log, and two products can't share a main repo.

## `products/<product>/sandbox.env`

Read by `scripts/sandbox.sh`, never run: only these keys are accepted, and their values are
checked.

```
# The product's repos, cloned by the agent into ~/src with its own GitHub login
REPOS="DanielDziubecki/shop"
# The sandbox's memory limit (MiB or GiB); 10GiB if left out
MEMORY=6GiB
# The sandbox's disk limit (whole GiB); 20GiB if left out (ADR-016)
DISK=30GiB
# How strictly the factory judges the work (ADR-097): mvp or production; production if left out
STAGE="mvp"
# Plan the next milestone while the current one is built (ADR-104): yes or no; no if left out
PLAN_AHEAD="yes"
# What the factory runs on a developer's work before the PR when CI runs `make check` anyway (ADR-153); `make check` if left out
CHECK_BEFORE_CI="make restore format build"
```

`STAGE="mvp"` is for a proof of concept on staging. Its critics and reviewer block only on an unmet
acceptance criterion, a broken main path, security, data or a weakened brake; edge cases, hardening
and polish become minor findings fixed after the beta starts. A review loop that runs out of rounds
with no blocker goes to the merge gate like an approval, not to Daniel. Every other brake stays: risk
tiers, Jev, tests and CI. Switch to `STAGE="production"` (or remove the line) to judge as strictly
as before.

`PLAN_AHEAD="yes"` keeps the factory's slots busy across milestones. While no plan of the product waits
for review or your `/approve`, the tick opens the next `### M<n> — title` section of the repo's
`docs/PRODUCT_PLAN.md` as an idea issue, `Plan M<n>: title` in `status:idea`. It is the first milestone
numbered above every GitHub milestone (`M1: …`) and every earlier `Plan M…` issue. The idea planner and
the plan critic plan it, and its tickets start once you `/approve`. `/reject` it and the tick moves on to
the milestone after it.

`CHECK_BEFORE_CI` names a shorter command than `make check`, run in the worktree without a shell, for a product
whose tests take minutes. Set it only when the repo's CI runs all of `make check` on every PR. It counts only
while the merge gate covers the product (`factory/config/attention.yml`): the gate merges nothing before CI is green.

## `products/<product>/allowlist.txt` (optional)

Hosts this product needs beyond the base list in
[`factory/sandbox/allowlist.txt`](../factory/sandbox/allowlist.txt), one plain host name per
line, each with a comment saying why. Incus 6.0 puts the ACL on the network all sandboxes share,
so every product's additions apply to every sandbox (ADR-011): keep them few. Add a host only
after `sandbox.sh denied` showed it refused for real work.

```
# Stripe's API: the payment integration tests call its test mode
api.stripe.com
# The product's staging on Railway: the deploy step runs the smoke suite against it from the sandbox
shop-staging.up.railway.app
```

After a change: `sudo bash scripts/sandbox.sh lockdown`.

## `products/<product>/deploy.yml` (optional)

How the factory deploys the product after a merge (ADR-062): the Railway services in deploy order,
the `staging` and `production` environments with their public URLs, the health path, the smoke
command (an argument list, run in the sandbox with `E2E_BASE_URL` set to staging's URL) and
timeouts. No secrets: the Railway tokens live in `~/.config/factory/railway.env` on the VPS. Without
the file, or with `enabled: false`, the product is never deployed. Staging's host goes in
`allowlist.txt`; production's never does, as it is checked from the VPS only. See docs/SETUP.md §17.

It is read as data, never run; an unknown key or a bad value stops every deploy of the product:

```yaml
# the switch: false stops every deploy
enabled: true
railway:
  # Railway service names, deployed in this order. worker first: its pre-deploy command applies the
  # migrations before the api runs on them
  services: [worker, api]
environments:
  staging:
    railway_environment: staging
    url: https://shop-staging.up.railway.app
  # production is optional (ADR-092); without this block merged work goes live on staging only
  # production:
  #   railway_environment: production
  #   url: https://shop.up.railway.app
# checked from the VPS after a production deploy, and again after a rollback: healthy on a 2xx
health:
  path: /health
  attempts: 10
  interval_seconds: 15
# runs in the sandbox at the deployed commit, as an argument list (no shell)
smoke:
  command: [make, e2e]
timeouts_minutes:
  deploy: 20   # one service's build and deploy on Railway, and a rollback
  smoke: 10
```
