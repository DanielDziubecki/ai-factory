# ADR-177 The sandbox proxy waits for its bridge and tries again — amends ADR-011

Status: accepted (2026-12-29)

Context: on 29 December 2026 the VPS was restarted for a new kernel, and afterwards no sandbox had network until Daniel
restarted `tinyproxy` by hand, half an hour later.
- `lockdown` makes tinyproxy listen on the address of the bridge `incusbr0`. The package's unit starts it after
  `network.target` only.
- tinyproxy had stopped again by 09:25:37. Incus made the bridge at 09:25:39 and was ready at 09:25:40.
- An address that doesn't exist can't be bound (`net.ipv4.ip_nonlocal_bind` is 0), and the unit has `Restart=no`. The same
  config started at once at 09:55, when the bridge was there.
- The sandboxes stayed closed: the ACL on the bridge is Incus's own and doesn't need the proxy.

Decision:
- `sandbox.sh lockdown` writes a systemd drop-in for tinyproxy. It starts after Incus is ready, waits up to 90 seconds until the
  bridge has the address the config names, and starts again 5 seconds after any failure, with no limit on the number of tries.
- The ACL, the allowlist and the proxy's config don't change. While the proxy is down, a sandbox reaches nothing.

Rejected:
- `ip_nonlocal_bind=1`, or listening on every address: the first changes the whole host, the second offers the proxy on
  the public interface and leaves only the firewall and `Allow` in front of it.
- Only the order after Incus: it fixes this boot, but not a proxy that fails for another reason.
- A cron job that restarts it: systemd already does this.

Consequences:
- A VPS that is already locked down gets the drop-in with the next `lockdown`, which also restarts the proxy: run it when no
  stage runs.
- If the bridge gets another address, `lockdown` has to run again, as before: the config names the address too.
- The panel (`factory ui`) still doesn't start at boot; it runs in tmux.
