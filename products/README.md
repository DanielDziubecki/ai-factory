# Products

One folder per product the factory builds: its **registration**, meaning what the factory allows
it (sandbox limits, extra hosts). The product itself, its code and its `docs/PRODUCT_PLAN.md`,
lives in its own repo; agents write that repo, so these settings stay here, out of their reach. The folder's name is the product's sandbox name:
lowercase letters, digits and `-`. Everything here is `risk:high` (it decides what a sandbox may
reach), so it changes only by PR with your approval.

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
```

## `products/<product>/allowlist.txt` (optional)

Hosts this product needs beyond the base list in
[`factory/sandbox/allowlist.txt`](../factory/sandbox/allowlist.txt), one plain host name per
line, each with a comment saying why. Incus 6.0 puts the ACL on the network all sandboxes share,
so every product's additions apply to every sandbox (ADR-011): keep them few. Add a host only
after `sandbox.sh denied` showed it refused for real work.

```
# Stripe's API: the payment integration tests call its test mode
api.stripe.com
```

After a change: `sudo bash scripts/sandbox.sh lockdown`.
