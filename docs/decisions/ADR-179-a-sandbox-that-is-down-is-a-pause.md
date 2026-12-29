# ADR-179 A sandbox that is down pauses its product and is named as such — amends ADR-038, ADR-053

Status: accepted (2026-12-29)

Context: on 29 December 2026 the VPS was restarted, and its sandbox proxy didn't come back for half an hour (ADR-177).
- A stage whose container was stopping crashed with "no user agent in sandbox household: run `sandbox.sh provision`". The user was
  there. The factory said this for every failure of `id -u agent`, whatever the cause.
- Two developer runs lost their provider as the network went down. Each used up its ticket's one automatic retry (ADR-053).
- After the restart the tick started every stage again, and each crashed in `git fetch` against a proxy that wasn't running.

Decision:
- Only `id` itself saying that the user doesn't exist asks for `provision`. Any other failure says that the sandbox doesn't
  answer, that it may be stopped, stopping or starting, and what Incus said.
- Before the tick starts stages on a product, it asks the product's sandbox to open a connection to its own proxy. If the sandbox
  doesn't answer or the proxy refuses, nothing starts on that product. The other products go on.
- That is one push for the product, not one per issue, with what to do. It goes out when the problem is seen the second time in a row,
  so a restart that heals within a round pushes nothing.
- A run that gave no output while its sandbox is down counts as a crash without a push: it runs again after the pause
  (ADR-038) and keeps its one retry.

Rejected:
- Asking an allowed host through the proxy: its outage would pause the product, and the question would cost a request each round.
- Restarting the proxy from the factory: it runs without root, and that stays so. systemd restarts it (ADR-177).
- A pause Daniel has to lift: the cause goes away by itself or with one command, and the next round sees it.

Consequences:
- Nothing opens: the probe only reads, and a sandbox without its proxy still reaches nothing.
- Each round with a stage due costs one short `incus exec` per product.
- A stage that crashes while its container stops still pushes once, now with the right cause.
- `factory stage` run by hand isn't held back; it fails with the same message.
