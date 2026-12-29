#!/usr/bin/env bash
# A product's sandbox (ADR-011): an Incus system container where agents work on that product, so
# a wrong command can damage the container but not the VPS, your logins or other products.
#
# Run as root on the VPS, from ~/src/ai-factory:
#   sudo bash scripts/sandbox.sh <command> [product] [args]
# For the whole VPS:  install, lockdown, denied, unlock
# For one product:    create, provision, files, images, repos, shell, snapshot, restore, status
# A new product: products/<product>/sandbox.env (see products/README.md), then install (once),
# create, provision, the agent's logins, repos, lockdown (once lockdown has run, provision works
# through the proxy, ADR-068). Every command checks before it changes anything, so running it
# again is safe.
#
# Inside, agents run as the user "agent", without sudo. Its logins (Claude, ChatGPT in Pi,
# GitHub) are its own; never copy dev's into it.
set -euo pipefail

IMAGE="images:ubuntu/24.04"
BRIDGE="incusbr0"
# ADR-016: sandboxes live on a btrfs pool inside one fixed-size file, so each gets a disk limit
# and all of them together can never fill the VPS's own disk
POOL="sandboxes"
POOL_SIZE="${SANDBOX_POOL_SIZE:-80GiB}"
AGENT="agent"
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT="$(cd "$HERE/.." && pwd)"
BASE_ALLOWLIST="$ROOT/factory/sandbox/allowlist.txt"
# the installers' hosts, allowed only while provision runs on a locked network (ADR-068)
PROVISION_ALLOWLIST="$ROOT/factory/sandbox/provision-allowlist.txt"
PRODUCTS="$ROOT/products"
# what the agent gets of the factory: only what its own setup needs, owned by root
FACTORY_INSIDE=/opt/factory
FACTORY_FILES="$FACTORY_INSIDE/scripts/logins.sh $FACTORY_INSIDE/scripts/pi-setup.sh $FACTORY_INSIDE/factory/pi-packages.txt"
ACL="sandbox-egress"
PROXY_PORT=8888
PROXY_CONF=/etc/tinyproxy/tinyproxy.conf
PROXY_FILTER=/etc/tinyproxy/sandbox-allowlist
PROXY_LOG=/var/log/tinyproxy/tinyproxy.log
PROXY_UNIT=/etc/systemd/system/tinyproxy.service.d/sandbox-bridge.conf
# the images the stages run in the sandbox's Docker; a test holds both to the C# code that uses them.
# The designer's screenshots (DesignTools.Image), and the secret scan of a developer's commits (SecretScan.Image)
SCREENSHOT_IMAGE="mcr.microsoft.com/playwright:v1.66.0-noble"
SCREENSHOT_IMAGE_ID="sha256:34fd38488e4367bb217f88795119f8f07eb2822ee8684d7f24d3430945319bbe"
SCAN_IMAGE="zricethezav/gitleaks@sha256:e1b35e12a8c6fa8901f060459cfb6b2fc4c484d3afbe3b029733a3bbfab07055"
# the self-test's hosts: one on the base allowlist, one that must never be on it
TEST_ALLOWED="api.nuget.org"
TEST_DENIED="example.com"

NAME=""
MEMORY="10GiB"
DISK="20GiB"
REPOS=()

say() { printf '\n== %s\n' "$*"; }
fail() { echo "$*" >&2; exit 1; }

# One owner/name pair from REPOS. GitHub owners are letters, digits and single hyphens, never
# starting with one; names may also hold . and _. "." and ".." would leave ~/src, and a leading
# "-" would be read as an option by gh.
valid_repo() {
    local owner=${1%%/*} name=${1#*/}
    [[ "$1" == */* && "$name" != */* ]] || return 1
    [[ "$owner" =~ ^[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?$ ]] || return 1
    [[ "$name" =~ ^[A-Za-z0-9_.][A-Za-z0-9_.-]*$ ]] || return 1
    [[ "$name" != "." && "$name" != ".." ]]
}

# Reads products/<product>/sandbox.env without running it: only known keys, checked values.
load_product() {
    local product=${1:-} file key value
    [ -n "$product" ] || fail "which product? usage: sandbox.sh <command> <product>"
    [[ "$product" =~ ^[a-z][a-z0-9-]{1,30}$ ]] || fail "product names are lowercase letters, digits and -: $product"
    file="$PRODUCTS/$product/sandbox.env"
    [ -f "$file" ] || fail "no $file (see products/README.md)"
    NAME="$product"
    # `|| [ -n "$key" ]` keeps a last line that has no newline; read returns false on it
    while IFS='=' read -r key value || [ -n "$key" ]; do
        [[ "$key" =~ ^[[:space:]]*(#|$) ]] && continue
        value="${value%\"}"; value="${value#\"}"
        case "$key" in
            MEMORY)
                [[ "$value" =~ ^[0-9]+(MiB|GiB)$ ]] || fail "$file: MEMORY must look like 4GiB"
                MEMORY="$value" ;;
            DISK)
                [[ "$value" =~ ^[0-9]+GiB$ ]] || fail "$file: DISK must look like 20GiB"
                DISK="$value" ;;
            REPOS)
                read -r -a REPOS <<<"$value"
                local repo seen=" "
                for repo in "${REPOS[@]}"; do
                    valid_repo "$repo" || fail "$file: REPOS holds owner/name pairs (no ., .. or leading -), not $repo"
                    # each repo is cloned to ~/src/<name>, so two with one name would collide
                    [[ "$seen" != *" ${repo#*/} "* ]] || fail "$file: two repos named ${repo#*/}"
                    seen+="${repo#*/} "
                done ;;
            STAGE)
                # read by the factory, not here (ADR-097)
                [[ "$value" =~ ^(mvp|production)$ ]] || fail "$file: STAGE is mvp or production" ;;
            PLAN_AHEAD)
                # read by the factory, not here (ADR-104)
                [[ "$value" =~ ^(yes|no)$ ]] || fail "$file: PLAN_AHEAD is yes or no" ;;
            CHECK_BEFORE_CI)
                # read by the factory (ADR-153), only checked here
                [[ "$value" =~ ^[A-Za-z0-9_./:=-]+(\ +[A-Za-z0-9_./:=-]+)*$ ]] || fail "$file: CHECK_BEFORE_CI is a command and its arguments" ;;
            *) fail "$file: unknown key $key (known: REPOS, MEMORY, DISK, STAGE, PLAN_AHEAD, CHECK_BEFORE_CI)" ;;
        esac
    done < "$file"
}

# The base allowlist plus every product's additions, one checked host per line. The proxy reads
# each line as a regular expression, so anything but a plain host name is refused here.
# Plain host names from the given allowlist files, sorted, once each; comments and blank lines skipped.
read_hosts() {
    local file host
    for file in "$@"; do
        [ -f "$file" ] || continue
        while read -r host || [ -n "$host" ]; do
            [[ "$host" =~ ^[[:space:]]*(#|$) ]] && continue
            host="${host//[[:space:]]/}"
            [[ "$host" =~ ^[a-z0-9]([a-z0-9-]*[a-z0-9])?(\.[a-z0-9]([a-z0-9-]*[a-z0-9])?)+$ ]] \
                || fail "$file: not a plain host name: $host"
            echo "$host"
        done < "$file"
    done | sort -u
}
allowlist() { read_hosts "$BASE_ALLOWLIST" "$PRODUCTS"/*/allowlist.txt; }

# The proxy's filter: one exact host per line becomes ^host$, with its dots escaped.
write_filter() { sed -E 's/\./\\./g; s/^/^/; s/$/$/' <<<"$1" > "$PROXY_FILTER"; }

# Whole GiB from a size like 80GiB; fails for anything else.
gib() { [[ "$1" =~ ^([0-9]+)GiB$ ]] && echo "${BASH_REMATCH[1]}"; }

# True if a pool of $1 GiB fits in $2 GiB of free disk with $3 GiB left over for the VPS itself.
pool_fits() { [ "$1" -gt 0 ] && [ $(( $2 - $1 )) -ge "$3" ]; }

# Lines in a file, 0 for an empty or missing one (grep -c prints 0 and exits 1 on no match).
count_lines() { local n; n=$(grep -c . "$1" 2>/dev/null) || true; echo "${n:-0}"; }

# True if `ufw show added` output ($1) holds the old rule that allowed every port from the bridge.
has_open_bridge_rule() { grep -qE "^ufw allow in on $BRIDGE( comment .*)?$" <<<"$1"; }

# How the proxy answered a refused host: curl exits 56 and reports the proxy's 403. Anything
# else (DNS, TLS, timeout) is a different failure and doesn't prove the filter works.
proxy_refused() { [ "$1" -eq 56 ] && grep -q '403' <<<"$2"; }

# Names of running instances on the bridge, from `incus list --format csv -c n,s` ($1).
running_instances() { awk -F, '$2 == "RUNNING" {print $1}' <<<"$1"; }

# Merges the proxy into the agent's Docker client config instead of replacing it, so registry
# logins and credential helpers survive. Refuses to write through a symlink the agent planted.
# Run inside the sandbox by python3: argv = config path, proxy URL.
DOCKER_MERGE_PY='
import json, os, sys
path, proxy = sys.argv[1], sys.argv[2]
if os.path.islink(path):
    os.unlink(path)
config = {}
if os.path.isfile(path):
    try:
        with open(path) as f:
            config = json.load(f)
    except ValueError:
        config = {}
config.setdefault("proxies", {})["default"] = {
    "httpProxy": proxy, "httpsProxy": proxy, "noProxy": "localhost,127.0.0.1"}
tmp = path + ".tmp"
with open(tmp, "w") as f:
    json.dump(config, f, indent=2)
    f.write("\n")
os.replace(tmp, path)
'

need_root() { [ "$(id -u)" -eq 0 ] || fail "run this as root (sudo)"; }
exists() { incus info "$NAME" >/dev/null 2>&1; }
# An instance with this name that sandbox.sh made (create marks it); refuses to touch any other.
ours() {
    exists || return 1
    [ "$(incus config get "$NAME" user.factory.product)" = "$NAME" ] \
        || fail "an instance named $NAME exists but wasn't made by sandbox.sh (no user.factory.product); not touching it"
}
# /etc/environment holds the proxy settings after lockdown; incus exec doesn't read it by itself.
inside() { incus exec "$NAME" -- bash -lc "set -a; [ -f /etc/environment ] && . /etc/environment; set +a; $*"; }
# Docker restarted with its start limit cleared first: provision and lockdown restart it within seconds,
# and once systemd hits start-limit-hit it never starts Docker again (job-radar, 2026-12-19).
DOCKER_RESTART='systemctl reset-failed docker.service docker.socket 2>/dev/null || true; systemctl restart docker && systemctl is-active --quiet docker'
bridge_ip() { incus network get "$BRIDGE" ipv4.address | cut -d/ -f1; }

# Incus from Zabbly (the Incus maintainers' own packages), its 6.0 LTS line. Ubuntu's 6.0.0
# doesn't have the AppArmor fix that lets Docker start containers inside a sandbox
# (lxc/incus#2624, in 6.0.6): runc fails on net.ipv4.ip_unprivileged_port_start. The key is
# pinned by fingerprint; a key with any other fingerprint is refused.
ZABBLY_KEY_URL="https://pkgs.zabbly.com/key.asc"
ZABBLY_FPR="4EFC590696CB15B87C73A3AD82CC8797C838DCFD"
ZABBLY_KEY=/etc/apt/keyrings/zabbly.asc
ZABBLY_SOURCES=/etc/apt/sources.list.d/zabbly-incus-lts-6.0.sources

# The primary key's fingerprint in `gpg --show-keys --with-colons` output (not a subkey's).
key_fingerprint() { awk -F: '$1 == "pub" {p = 1; next} p && $1 == "fpr" {print $10; exit}' <<<"$1"; }

# An Incus version (an epoch and a build suffix allowed) that has the nesting fix: 6.0.6 or
# later in the 6.0 LTS line, 6.19 or later after it.
nesting_fixed() {
    local v=${1#*:}
    [[ "$v" =~ ^([0-9]+)\.([0-9]+)(\.([0-9]+))? ]] || return 1
    local major=${BASH_REMATCH[1]} minor=${BASH_REMATCH[2]} patch=${BASH_REMATCH[4]:-0}
    if [ "$major" -eq 6 ] && [ "$minor" -eq 0 ]; then
        [ "$patch" -ge 6 ]
    else
        [ "$major" -gt 6 ] || [ "$minor" -ge 19 ]
    fi
}

# The apt source for Zabbly's 6.0 LTS line, for one suite and architecture.
zabbly_sources() {
    printf 'Enabled: yes\nTypes: deb\nURIs: https://pkgs.zabbly.com/incus/lts-6.0\nSuites: %s\nComponents: main\nArchitectures: %s\nSigned-By: %s\n' \
        "$1" "$2" "$ZABBLY_KEY"
}

incus_repo() {
    local key fpr sources
    if [ ! -s "$ZABBLY_KEY" ]; then
        key="$(curl -fsSL "$ZABBLY_KEY_URL")" || fail "couldn't download $ZABBLY_KEY_URL"
        fpr="$(key_fingerprint "$(gpg --show-keys --with-colons <<<"$key" 2>/dev/null)")"
        [ "$fpr" = "$ZABBLY_FPR" ] || fail "the key at $ZABBLY_KEY_URL has fingerprint ${fpr:-none}, not $ZABBLY_FPR; not adding it"
        install -d -m 755 /etc/apt/keyrings
        printf '%s\n' "$key" > "$ZABBLY_KEY"
        chmod 644 "$ZABBLY_KEY"
    fi
    # the file already there is checked too: apt trusts whatever it holds for this source
    fpr="$(key_fingerprint "$(gpg --show-keys --with-colons "$ZABBLY_KEY" 2>/dev/null)")"
    [ "$fpr" = "$ZABBLY_FPR" ] || fail "$ZABBLY_KEY has fingerprint ${fpr:-none}, not $ZABBLY_FPR; remove it and run install again"
    # shellcheck source=/dev/null
    sources="$(zabbly_sources "$(. /etc/os-release && echo "$VERSION_CODENAME")" "$(dpkg --print-architecture)")"
    if [ "$(cat "$ZABBLY_SOURCES" 2>/dev/null)" != "$sources" ]; then
        say "apt source: Incus 6.0 LTS from Zabbly"
        printf '%s\n' "$sources" > "$ZABBLY_SOURCES"
    fi
}

# Incus, its storage and network, and the firewall rules its network needs on this VPS.
cmd_install() {
    incus_repo
    local before after
    before="$(dpkg-query -W -f='${Version}' incus 2>/dev/null || true)"
    if [ -z "$before" ] || ! nesting_fixed "$before"; then
        say "installing Incus 6.0 LTS from Zabbly${before:+ (replacing $before)}"
        DEBIAN_FRONTEND=noninteractive apt-get update -q
        DEBIAN_FRONTEND=noninteractive apt-get install -y -q incus
        after="$(dpkg-query -W -f='${Version}' incus)"
        nesting_fixed "$after" || fail "Incus $after still lacks the fix for Docker inside a sandbox (6.0.6 or later)"
        if [ -n "$before" ]; then
            local running
            running="$(running_instances "$(incus list --format csv -c n,s)")"
            [ -z "$running" ] || say "restart running instances to get the fix: $(tr '\n' ' ' <<<"$running")(incus restart <name>)"
        fi
    fi
    if [ -z "$(incus storage list --format csv 2>/dev/null)" ]; then
        say "first-time Incus setup: a storage pool and the $BRIDGE network"
        incus admin init --minimal
    fi
    incus network show "$BRIDGE" >/dev/null || fail "Incus has no network $BRIDGE; this script expects the one 'incus admin init --minimal' makes"
    if ! incus storage show "$POOL" >/dev/null 2>&1; then
        local size free
        size="$(gib "$POOL_SIZE")" || fail "SANDBOX_POOL_SIZE must look like 80GiB"
        free="$(df -BG --output=avail /var/lib/incus | tail -n 1 | tr -dc '0-9')"
        pool_fits "$size" "$free" 15 \
            || fail "a ${size} GiB pool doesn't fit: ${free} GiB free on /var/lib/incus, and the VPS keeps 15 GiB. Set SANDBOX_POOL_SIZE lower."
        command -v mkfs.btrfs >/dev/null || DEBIAN_FRONTEND=noninteractive apt-get install -y -q btrfs-progs
        say "storage pool $POOL: btrfs in one ${size} GiB file, so sandboxes can't fill the VPS's disk"
        incus storage create "$POOL" btrfs size="$POOL_SIZE" </dev/null
    fi
    local admin="${SUDO_USER:-}"
    if [ -n "$admin" ] && [ "$admin" != root ]; then
        usermod -aG incus-admin "$admin"
        say "$admin can manage Incus after logging in again (incus-admin equals root, like docker)"
    fi
    # ADR-009: the VPS always has its firewall on; without it, these rules would protect nothing
    command -v ufw >/dev/null || fail "ufw is missing; run scripts/vps-setup.sh base first"
    ufw status | grep -q "Status: active" || fail "the VPS firewall is off; run scripts/vps-setup.sh base first"
    say "firewall: from the sandboxes, only DHCP, DNS and the proxy reach the VPS itself"
    # an earlier version allowed every port on the VPS from the sandbox network; narrow it, and
    # fail if the delete fails rather than carry on with the old rule in place
    if has_open_bridge_rule "$(ufw show added)"; then
        ufw delete allow in on "$BRIDGE" >/dev/null || fail "couldn't remove the old rule allowing every port from $BRIDGE"
        has_open_bridge_rule "$(ufw show added)" && fail "the old rule allowing every port from $BRIDGE is still there"
        echo "  removed the old rule allowing every port from $BRIDGE"
    fi
    ufw allow in on "$BRIDGE" to any port 67 proto udp comment 'Incus sandbox: DHCP'
    ufw allow in on "$BRIDGE" to any port 53 comment 'Incus sandbox: DNS'
    ufw allow in on "$BRIDGE" to any port "$PROXY_PORT" proto tcp comment 'Incus sandbox: allowlist proxy'
    ufw route allow in on "$BRIDGE" comment 'Incus sandbox: outgoing'
    ufw route allow out on "$BRIDGE" comment 'Incus sandbox: replies'
    if systemctl is-active --quiet docker 2>/dev/null; then
        say "Docker on the VPS drops forwarded traffic; letting the sandbox's through"
        # && between the two rules: if the first fails, the service fails instead of looking active
        cat > /etc/systemd/system/incus-docker-forward.service <<EOF
[Unit]
Description=Let the Incus sandbox's traffic through Docker's forwarding rules
After=docker.service
Requires=docker.service
PartOf=docker.service

[Service]
Type=oneshot
RemainAfterExit=yes
ExecStart=/bin/sh -c '{ iptables -C DOCKER-USER -i $BRIDGE -j ACCEPT 2>/dev/null || iptables -I DOCKER-USER -i $BRIDGE -j ACCEPT; } && { iptables -C DOCKER-USER -o $BRIDGE -m conntrack --ctstate RELATED,ESTABLISHED -j ACCEPT 2>/dev/null || iptables -I DOCKER-USER -o $BRIDGE -m conntrack --ctstate RELATED,ESTABLISHED -j ACCEPT; }'

[Install]
WantedBy=docker.service
EOF
        systemctl daemon-reload
        systemctl enable --now incus-docker-forward.service
    fi
}

# The container itself: Ubuntu 24.04, Docker allowed inside it (nesting), a memory limit, its
# network card on the sandbox bridge whatever the default profile says.
cmd_create() {
    command -v incus >/dev/null || fail "run install first"
    if ours; then
        say "sandbox $NAME exists"
    else
        incus storage show "$POOL" >/dev/null 2>&1 || fail "no storage pool $POOL; run install first"
        say "creating sandbox $NAME ($IMAGE, memory limit $MEMORY, disk limit $DISK)"
        # </dev/null: without a terminal, incus reads a YAML definition from stdin and waits.
        # -s gives the instance its own root device on the pool, which carries the size limit.
        incus init "$IMAGE" "$NAME" -s "$POOL" -c security.nesting=true -c limits.memory="$MEMORY" \
            -c user.factory.product="$NAME" </dev/null
        # pin the NIC to the bridge lockdown protects, instead of whatever the profile attaches
        incus config device override "$NAME" eth0 network="$BRIDGE" </dev/null 2>/dev/null \
            || incus config device add "$NAME" eth0 nic network="$BRIDGE" name=eth0 </dev/null
        incus start "$NAME" </dev/null
    fi
    incus config set "$NAME" limits.memory="$MEMORY"
    # a sandbox made before ADR-016 sits on the unlimited dir pool; a size can't be set there
    [ "$(incus config device get "$NAME" root pool 2>/dev/null)" = "$POOL" ] \
        || fail "$NAME isn't on the $POOL pool, so its disk can't be limited; recreate it (ADR-016)"
    incus config device set "$NAME" root size="$DISK" </dev/null
    [ "$(incus config device get "$NAME" eth0 network 2>/dev/null)" = "$BRIDGE" ] \
        || fail "$NAME's network card isn't on $BRIDGE, so lockdown wouldn't cover it"
}

# Waits until the sandbox can reach GitHub over HTTPS, or explains why it can't. Bash's own
# /dev/tcp needs no curl, which a fresh image may not have yet. On a locked network (a proxy given)
# the sandbox can reach only the proxy, so that is what it waits for.
wait_for_internet() {
    local proxy=${1:-} target="github.com/443"
    if [ -n "$proxy" ]; then target="$(bridge_ip)/$PROXY_PORT"; fi
    for _ in $(seq 1 30); do
        inside "timeout 5 bash -c 'exec 3<>/dev/tcp/$target' 2>/dev/null" && return 0
        sleep 2
    done
    if [ -n "$proxy" ]; then
        fail "the sandbox can't reach the proxy at ${target/\//:}. Check: incus list (does $NAME have an address?),
then systemctl status tinyproxy, and run lockdown again."
    fi
    fail "the sandbox can't reach github.com:443. Check: incus list (does $NAME have an address?),
then the firewall rules from 'install' (sudo ufw status verbose) and Docker's (sudo iptables -L DOCKER-USER)."
}

# True once lockdown has put the ACL on the sandbox network.
locked() { [ "$(incus network get "$BRIDGE" security.acls 2>/dev/null)" = "$ACL" ]; }

# ADR-068: on a locked network, provision goes through the proxy. The installers' hosts
# (factory/sandbox/provision-allowlist.txt) join the proxy's filter only while it runs: every
# exit, failed or not, puts the filter back to the allowlist alone. The proxy serves every
# sandbox, so for those minutes the others may reach the installers' hosts too; nothing else.
open_installers() {
    local hosts extra
    hosts="$(allowlist)" || exit 1
    extra="$(read_hosts "$PROVISION_ALLOWLIST")" || exit 1
    [ -n "$extra" ] || fail "no hosts in $PROVISION_ALLOWLIST"
    say "the sandbox network is locked: provisioning through the proxy, with the installers' $(grep -c . <<<"$extra") hosts allowed until it ends"
    trap close_installers EXIT
    write_filter "$(sort -u <<<"$hosts"$'\n'"$extra")"
    systemctl restart tinyproxy
}

close_installers() {
    trap - EXIT
    local hosts
    if ! hosts="$(allowlist)"; then
        echo "couldn't read the allowlist, so the installers' hosts may still be allowed: run lockdown" >&2
        return 1
    fi
    write_filter "$hosts"
    if systemctl restart tinyproxy; then
        echo "  the proxy allows the allowlist alone again"
    else
        echo "tinyproxy didn't restart, so the installers' hosts may still be allowed: run lockdown" >&2
        return 1
    fi
}

# Everything inside, built by the same sections as the VPS (scripts/vps-setup.sh) for the user
# "agent", then a snapshot called "clean" to return to. The product's repos come later (repos),
# after the agent's own GitHub login.
cmd_provision() {
    ours || fail "run create first"
    local proxy=""
    if locked; then
        proxy="http://$(bridge_ip):$PROXY_PORT"
        open_installers
        say "proxy settings inside $NAME"
        proxy_inside "$proxy"
    fi
    say "waiting for the sandbox's network"
    wait_for_internet "$proxy"
    say "base packages inside"
    inside 'export DEBIAN_FRONTEND=noninteractive; apt-get update -q && apt-get install -y -q git make curl ca-certificates tmux gh sudo python3'
    incus file push --uid 0 --gid 0 "$HERE/vps-setup.sh" "$NAME/root/vps-setup.sh"
    say "user, Docker and tools inside, for $AGENT"
    inside "DEV_USER=$AGENT bash /root/vps-setup.sh user docker tools"
    # vps-setup adds its user to sudo; inside the sandbox the agent gets no sudo at all
    if inside "id -nG $AGENT | grep -qw sudo"; then
        inside "gpasswd -d $AGENT sudo >/dev/null"
    fi
    inside "id -nG $AGENT | grep -qw sudo" && fail "couldn't take sudo away from $AGENT"
    inside "$DOCKER_RESTART" || fail "Docker didn't start in $NAME: incus exec $NAME -- journalctl -u docker -n 30"
    say "the factory's setup files in $FACTORY_INSIDE (owned by root; the agent can read, not change)"
    push_factory_files
    if [ -n "$proxy" ]; then
        # again, now that Docker and the agent exist; then the proof lockdown gives
        say "proxy settings inside $NAME, for Docker and $AGENT"
        proxy_inside "$proxy"
        close_installers
        say "self-test in $NAME"
        selftest "$proxy"
    fi
    say "the stages' Docker images in $NAME"
    push_images
    local snapshots
    snapshots="$(incus snapshot list "$NAME" --format csv)" || fail "couldn't list $NAME's snapshots"
    if ! grep -q '^clean,' <<<"$snapshots"; then
        say "snapshot: clean"
        incus snapshot create "$NAME" clean
    fi
    say "done. Next, as $AGENT inside (sudo bash scripts/sandbox.sh shell $NAME):"
    echo "  bash $FACTORY_INSIDE/scripts/logins.sh && bash $FACTORY_INSIDE/scripts/pi-setup.sh install"
    if [ -n "$proxy" ]; then
        echo "then: sudo bash scripts/sandbox.sh repos $NAME (the network is already locked, and $NAME passed its self-test)"
    else
        echo "then: sudo bash scripts/sandbox.sh repos $NAME, and lockdown"
    fi
}

# The factory's setup files inside, owned by root in root's folders, so the agent can read them
# but not change them. incus file push keeps the owner number a file has on the VPS, and dev's
# there can be the agent's inside (both 1001), so the owner is given explicitly and then checked.
# Old copies are removed first: provision before this fix left them owned by the agent, and a new
# file means no write handle the agent still holds on the old one reaches it.
push_factory_files() {
    inside "install -d -o root -g root -m 755 $FACTORY_INSIDE $FACTORY_INSIDE/scripts $FACTORY_INSIDE/factory"
    inside "rm -f $FACTORY_FILES"
    incus file push --uid 0 --gid 0 --mode 0755 "$HERE/logins.sh" "$HERE/pi-setup.sh" "$NAME$FACTORY_INSIDE/scripts/"
    incus file push --uid 0 --gid 0 --mode 0644 "$ROOT/factory/pi-packages.txt" "$NAME$FACTORY_INSIDE/factory/"
    local owners
    owners="$(inside "stat -c '%u:%g %n' $FACTORY_INSIDE $FACTORY_INSIDE/scripts $FACTORY_INSIDE/factory $FACTORY_FILES")" \
        || fail "couldn't check the owner of $FACTORY_INSIDE's files"
    all_root_owned "$owners" \
        || fail "files in $FACTORY_INSIDE aren't all owned by root, so the agent could change them:
$(grep -v '^0:0 ' <<<"$owners")"
    # owned by root isn't enough: a root-owned file with mode 666 is still the agent's to change
    local modes
    modes="$(inside "stat -c '%a %n' $FACTORY_INSIDE $FACTORY_INSIDE/scripts $FACTORY_INSIDE/factory $FACTORY_FILES")" \
        || fail "couldn't check the modes of $FACTORY_INSIDE's files"
    none_writable_by_others "$modes" \
        || fail "files in $FACTORY_INSIDE are writable by group or others, so the agent could change them:
$modes"
    echo "  ok    the factory's files are root's and read-only for the agent"
}

# True if no line of `stat -c '%a %n'` output ($1) has the group or others write bit, and there
# is one.
none_writable_by_others() {
    local mode name
    [ -n "$1" ] || return 1
    while read -r mode name; do
        [[ "$mode" =~ ^[0-7]{3,4}$ ]] || return 1
        (( (8#$mode & 8#022) == 0 )) || return 1
    done <<<"$1"
}

# Puts the factory's files right in an existing sandbox, without network: after a restore, or
# for a sandbox provisioned before they were pushed as root.
cmd_files() {
    ours || fail "no sandbox $NAME; run create first"
    say "the factory's setup files in $FACTORY_INSIDE"
    push_factory_files
}

# True if every line of `stat -c '%u:%g %n'` output ($1) is owned by root (0:0), and there is one.
all_root_owned() { [ -n "$1" ] && ! grep -qv '^0:0 ' <<<"$1"; }

# The images the factory's stages need in the sandbox's Docker (household's first designer run crashed
# without one). The screenshots' image comes from the VPS, as its registry isn't on the allowlist; the
# scan's from Docker Hub, which is. An image that is there already is left alone.
push_images() {
    if inside "docker image inspect $SCREENSHOT_IMAGE_ID >/dev/null 2>&1"; then
        echo "  ok    $SCREENSHOT_IMAGE is there"
    else
        docker image inspect "$SCREENSHOT_IMAGE" >/dev/null 2>&1 || docker pull -q "$SCREENSHOT_IMAGE" \
            || fail "couldn't pull $SCREENSHOT_IMAGE on the VPS"
        # a tag can move: only the image the factory pins goes in
        [ "$(docker image inspect --format '{{.Id}}' "$SCREENSHOT_IMAGE")" = "$SCREENSHOT_IMAGE_ID" ] \
            || fail "$SCREENSHOT_IMAGE on the VPS isn't the pinned $SCREENSHOT_IMAGE_ID"
        docker save "$SCREENSHOT_IMAGE" | incus exec "$NAME" -- docker load || fail "couldn't load $SCREENSHOT_IMAGE into $NAME"
        inside "docker image inspect $SCREENSHOT_IMAGE_ID >/dev/null 2>&1" || fail "$SCREENSHOT_IMAGE was loaded into $NAME, but not as $SCREENSHOT_IMAGE_ID"
        echo "  ok    $SCREENSHOT_IMAGE loaded from the VPS"
    fi
    inside "docker image inspect $SCAN_IMAGE >/dev/null 2>&1 || docker pull -q $SCAN_IMAGE" \
        || fail "couldn't pull $SCAN_IMAGE in $NAME"
    echo "  ok    $SCAN_IMAGE is there"
}

# The same for an existing sandbox: one provisioned before the images were part of it, or after a restore.
cmd_images() {
    ours || fail "no sandbox $NAME; run create and provision"
    say "the stages' Docker images in $NAME"
    push_images
}

# The product's repos, cloned by the agent with its own GitHub login. REPOS was checked by
# load_product, so each value is a plain owner/name.
cmd_repos() {
    ours || fail "no sandbox $NAME; run create and provision"
    [ "${#REPOS[@]}" -gt 0 ] || { say "products/$NAME/sandbox.env lists no REPOS"; return; }
    # public repos, cloned without credentials: the sandbox has no GitHub login (ADR-022)
    local repo
    for repo in "${REPOS[@]}"; do
        say "$repo"
        incus exec "$NAME" -- su -l "$AGENT" -c \
            "set -a; . /etc/environment; set +a; mkdir -p ~/src && { [ -d ~/src/${repo#*/}/.git ] || git clone -q 'https://github.com/$repo.git' ~/src/'${repo#*/}'; }"
    done
}

# A shell as the agent inside the sandbox. Herdr can run the same command in a pane.
cmd_shell() {
    ours || fail "no sandbox $NAME; run install, create and provision"
    exec incus exec "$NAME" -- su -l "$AGENT"
}

cmd_snapshot() {
    [ $# -eq 1 ] || fail "usage: snapshot <name>"
    ours || fail "no sandbox $NAME"
    incus snapshot create "$NAME" "$1"
    incus snapshot list "$NAME"
}

# Puts the whole sandbox back to a snapshot. Everything since then is lost. A snapshot taken
# before lockdown has no proxy settings, so lockdown runs again afterwards.
cmd_restore() {
    [ $# -eq 1 ] || fail "usage: restore <name>"
    [ "${CONFIRM_RESTORE:-}" = "yes" ] || fail "restoring loses everything in $NAME since snapshot $1; run again with CONFIRM_RESTORE=yes"
    ours || fail "no sandbox $NAME"
    incus snapshot restore "$NAME" "$1"
    echo "restored $NAME to $1"
    # a snapshot from before the factory's files were root's brings agent-owned copies back
    push_factory_files
    if [ "$(incus network get "$BRIDGE" security.acls)" = "$ACL" ]; then
        echo "the network is locked down: run 'sudo bash scripts/sandbox.sh lockdown' to put the proxy settings back"
    fi
}

cmd_status() {
    ours || fail "no sandbox $NAME"
    incus list "$NAME" -c ns4
    echo "memory limit: $(incus config get "$NAME" limits.memory)"
    echo "disk limit: $(incus config device get "$NAME" root size 2>/dev/null || echo "none (not on the $POOL pool)")"
    echo "snapshots:"; incus snapshot list "$NAME" --format csv | cut -d, -f1 | sed 's/^/  /'
    inside 'curl -fsSI --max-time 5 https://github.com >/dev/null 2>&1' \
        && echo "internet: ok" || echo "internet: NOT reachable (see install)"
    inside "id $AGENT >/dev/null 2>&1" && echo "agent user: ok" || echo "agent user: missing (run provision)"
    # Testcontainers needs this: the agent in the docker group, and Docker able to start a container
    incus exec "$NAME" -- su -l "$AGENT" -c "docker run --rm hello-world >/dev/null 2>&1" \
        && echo "docker: runs containers as $AGENT" || echo "docker: can't run a container as $AGENT (see install)"
    inside "docker image inspect $SCREENSHOT_IMAGE_ID $SCAN_IMAGE >/dev/null 2>&1" \
        && echo "stage images: ok" || echo "stage images: missing (run images)"
    if [ "$(incus network get "$BRIDGE" security.acls)" = "$ACL" ]; then
        echo "network: locked down, $(count_lines "$PROXY_FILTER") hosts allowed"
    else
        echo "network: OPEN (run lockdown)"
    fi
    local repo
    for repo in "${REPOS[@]}"; do
        incus exec "$NAME" -- su -l "$AGENT" -c "git -C ~/src/${repo#*/} remote get-url origin 2>/dev/null" \
            | grep -qiE "[/:]$repo(\.git)?$" \
            && echo "repo $repo: ok" || echo "repo $repo: missing or another repo in its folder (run repos)"
    done
}

# ADR-177: tinyproxy listens on the bridge's address, which exists only once Incus has made the bridge.
# At boot the package's unit starts before that, can't bind, and never tries again, so every sandbox
# stays without network. This drop-in starts it after Incus, waits for the address (the start timeout
# ends the wait), and starts it again after any failure, without a limit. $1 is the bridge's address.
proxy_unit() {
    printf '%s\n' \
        "# Written by scripts/sandbox.sh lockdown (ADR-177)" \
        "[Unit]" \
        "After=incus.service incus-startup.service" \
        "StartLimitIntervalSec=0" \
        "" \
        "[Service]" \
        "ExecStartPre=/bin/sh -c 'until ip -4 -o addr show dev $BRIDGE 2>/dev/null | grep -qF \" $1/\"; do sleep 1; done'" \
        "TimeoutStartSec=90" \
        "Restart=on-failure" \
        "RestartSec=5"
}

install_proxy_unit() {
    mkdir -p "$(dirname "$PROXY_UNIT")"
    proxy_unit "$1" > "$PROXY_UNIT"
    systemctl daemon-reload
}

# ADR-011: every sandbox may connect only to the allowlisted hosts (the base list plus every
# product's additions). A proxy on the VPS (tinyproxy) lets through only those names; an Incus
# ACL on the sandbox network drops everything that doesn't go through the proxy. The proxy
# settings go into every sandbox, and each one runs the self-test.
cmd_lockdown() {
    command -v incus >/dev/null || fail "run install first"
    [ -s "$BASE_ALLOWLIST" ] || fail "missing $BASE_ALLOWLIST"
    local ip subnet proxy hosts list
    hosts="$(allowlist)" || exit 1
    ip="$(bridge_ip)"
    subnet="$(incus network get "$BRIDGE" ipv4.address)"
    proxy="http://$ip:$PROXY_PORT"
    # a failed listing must not look like "no sandboxes"
    list="$(sandboxes)" || fail "couldn't list the sandboxes (incus list failed)"

    if ! command -v tinyproxy >/dev/null; then
        say "installing tinyproxy"
        DEBIAN_FRONTEND=noninteractive apt-get install -y -q tinyproxy
    fi
    say "proxy on $ip:$PROXY_PORT, allowing $(grep -c . <<<"$hosts") hosts"
    write_filter "$hosts"
    [ -f "$PROXY_CONF.orig" ] || cp "$PROXY_CONF" "$PROXY_CONF.orig"
    # a host:port with nothing else, so it can't add lines to the config
    if [ -n "${SANDBOX_UPSTREAM:-}" ] && ! [[ "$SANDBOX_UPSTREAM" =~ ^[A-Za-z0-9.-]+:[0-9]+$ ]]; then
        fail "SANDBOX_UPSTREAM must be host:port"
    fi
    {
        echo "# Written by scripts/sandbox.sh lockdown; the package's original is $PROXY_CONF.orig"
        echo "User tinyproxy"
        echo "Group tinyproxy"
        echo "Port $PROXY_PORT"
        echo "Listen $ip"
        echo "Timeout 600"
        echo "MaxClients 100"
        echo "LogFile \"$PROXY_LOG\""
        echo "LogLevel Connect"
        echo "PidFile \"/run/tinyproxy/tinyproxy.pid\""
        echo "Allow $subnet"
        echo "Filter \"$PROXY_FILTER\""
        echo "FilterType ere"
        echo "FilterDefaultDeny Yes"
        echo "ConnectPort 443"
        # only for a VPS that itself must go through another proxy
        if [ -n "${SANDBOX_UPSTREAM:-}" ]; then echo "Upstream http $SANDBOX_UPSTREAM"; fi
    } > "$PROXY_CONF"
    install_proxy_unit "$ip"
    systemctl enable tinyproxy >/dev/null || fail "couldn't enable tinyproxy at boot"
    systemctl restart tinyproxy

    say "Incus ACL $ACL: from the sandbox network, only DNS and the proxy"
    # without a terminal, `acl create` waits to read a definition from stdin; give it none
    incus network acl show "$ACL" >/dev/null 2>&1 || incus network acl create "$ACL" </dev/null
    printf '%s\n' \
        "description: Sandbox egress (ADR-011). Written by scripts/sandbox.sh lockdown." \
        "egress:" \
        "- {action: allow, state: enabled, protocol: tcp, destination: $ip/32, destination_port: \"$PROXY_PORT\", description: proxy}" \
        "- {action: allow, state: enabled, protocol: udp, destination: $ip/32, destination_port: \"53\", description: DNS}" \
        "- {action: allow, state: enabled, protocol: tcp, destination: $ip/32, destination_port: \"53\", description: DNS}" \
        "ingress: []" | incus network acl edit "$ACL"
    incus network set "$BRIDGE" security.acls="$ACL" \
        security.acls.default.egress.action=reject security.acls.default.ingress.action=reject

    local sandbox
    for sandbox in $list; do
        NAME="$sandbox"
        say "proxy settings inside $NAME"
        proxy_inside "$proxy"
        say "self-test in $NAME"
        selftest "$proxy"
    done
    if [ -z "$list" ]; then
        say "WARNING: no product sandbox yet, so nothing was tested"
        echo "  The proxy and the network ACL are on: other containers on $BRIDGE can reach only DNS"
        echo "  and the proxy (so the allowlist, if they are set to use it, else nothing). Run"
        echo "  lockdown again after create and provision of the first product to get its self-test."
    fi
}

# The sandboxes this script made (create marks them), so lockdown reaches every product's.
# Fails if Incus can't be asked, so the caller can tell that from "none".
sandboxes() {
    local out
    out="$(incus list --format csv -c n,config:user.factory.product)" || return 1
    awk -F, '$2 != "" {print $1}' <<<"$out"
}

# Replaces the proxy settings in an /etc/environment file (run inside the sandbox; defined here so
# it can be tested). NODE_USE_ENV_PROXY=1: Node's http/https and fetch ignore the *_PROXY
# variables without it (Node 22.21+), so a Node tool such as the pi-claude-code relay would
# connect directly, and the ACL refuses that. Running it again leaves one copy of each line.
rewrite_environment() {
    local file=$1 proxy=$2
    sed -i -E '/^(https?_proxy|HTTPS?_PROXY|no_proxy|NO_PROXY|NODE_USE_ENV_PROXY)=/d' "$file"
    printf '%s\n' "https_proxy=$proxy" "HTTPS_PROXY=$proxy" "http_proxy=$proxy" "HTTP_PROXY=$proxy" \
        "no_proxy=localhost,127.0.0.1" "NO_PROXY=localhost,127.0.0.1" "NODE_USE_ENV_PROXY=1" >> "$file"
}

proxy_inside() {
    local proxy=$1
    incus exec "$NAME" -- env PROXY="$proxy" AGENT="$AGENT" MERGE="$DOCKER_MERGE_PY" RESTART="$DOCKER_RESTART" \
        REWRITE="$(declare -f rewrite_environment)" bash -s <<'INSIDE'
set -euo pipefail
eval "$REWRITE"
rewrite_environment /etc/environment "$PROXY"
printf 'Acquire::http::Proxy "%s";\nAcquire::https::Proxy "%s";\n' "$PROXY" "$PROXY" > /etc/apt/apt.conf.d/95sandbox-proxy
if command -v docker >/dev/null; then
    mkdir -p /etc/systemd/system/docker.service.d
    printf '[Service]\nEnvironment=HTTPS_PROXY=%s HTTP_PROXY=%s NO_PROXY=localhost,127.0.0.1\n' "$PROXY" "$PROXY" \
        > /etc/systemd/system/docker.service.d/sandbox-proxy.conf
    systemctl daemon-reload
    bash -c "$RESTART" || { echo "Docker didn't start after the proxy settings: journalctl -u docker -n 30" >&2; exit 1; }
fi
# containers and image builds started by the agent's Docker get the proxy too. The agent owns its
# home, so a symlinked ~/.docker could point root's write anywhere: replace it with a real folder.
if id "$AGENT" >/dev/null 2>&1; then
    dir="/home/$AGENT/.docker"
    if [ -L "$dir" ]; then rm -f "$dir"; fi
    install -d -o "$AGENT" -g "$AGENT" -m 700 "$dir"
    python3 -c "$MERGE" "$dir/config.json" "$PROXY"
    chown -h "$AGENT:$AGENT" "$dir/config.json"
fi
INSIDE
}

# Proves three things, each on its own: a direct connection fails even to an allowed host (the
# ACL works, not just the name filter); an allowed host answers through the proxy with HTTP 200;
# a host outside the list is refused by the proxy itself (its 403), not by some other failure.
selftest() {
    local proxy=$1 ok=1 code err rc
    if inside "curl -s -o /dev/null --noproxy '*' --max-time 8 https://$TEST_ALLOWED"; then
        echo "  FAIL  a direct connection to $TEST_ALLOWED got out: the ACL isn't working"; ok=0
    else
        echo "  ok    direct connections are blocked, even to an allowed host"
    fi
    code="$(inside "curl -s -o /dev/null -w '%{http_code}' --proxy $proxy --max-time 15 https://$TEST_ALLOWED/v3/index.json" || true)"
    if [ "$code" = "200" ]; then
        echo "  ok    an allowed host answers through the proxy ($TEST_ALLOWED: HTTP 200)"
    else
        echo "  FAIL  $TEST_ALLOWED through the proxy gave HTTP '$code', not 200"; ok=0
    fi
    rc=0; err="$(inside "curl -sS -o /dev/null --proxy $proxy --max-time 15 https://$TEST_DENIED" 2>&1)" || rc=$?
    if proxy_refused "$rc" "$err"; then
        echo "  ok    hosts outside the allowlist are refused by the proxy ($TEST_DENIED: 403)"
    elif [ "$rc" -eq 0 ]; then
        echo "  FAIL  a host outside the allowlist got through ($TEST_DENIED)"; ok=0
    else
        echo "  FAIL  $TEST_DENIED failed, but not with the proxy's refusal (curl $rc: $err)"; ok=0
    fi
    node_check || ok=0
    if inside 'command -v docker >/dev/null'; then
        local pulled
        rc=0; pulled="$(inside 'docker pull -q hello-world 2>&1')" || rc=$?
        if [ "$rc" -eq 0 ]; then
            echo "  ok    Docker pulls images through the proxy"
        elif grep -q 'toomanyrequests' <<<"$pulled"; then
            # Docker Hub's own rate-limit answer: it was reached, so the path works
            echo "  ok    Docker reaches its registry through the proxy (Docker Hub is rate-limiting this IP right now)"
        else
            echo "  FAIL  Docker can't pull images through the proxy: $(tail -n 1 <<<"$pulled")"; ok=0
        fi
    fi
    [ "$ok" -eq 1 ] || fail "lockdown self-test failed"
}

# Node with the sandbox's environment and no proxy option of its own, as a Node tool (the
# pi-claude-code relay) runs: it must reach an allowed host through the proxy. Skipped without node.
node_check() {
    inside 'command -v node >/dev/null' || return 0
    local got
    got="$(inside "NODE_NO_WARNINGS=1 node -e 'require(\"https\").get(\"https://$TEST_ALLOWED/v3/index.json\",r=>{console.log(r.statusCode);r.resume()}).on(\"error\",e=>console.log(e.code||e.message))'" 2>&1 || true)"
    if [ "$got" = "200" ]; then
        echo "  ok    Node uses the proxy from /etc/environment ($TEST_ALLOWED: HTTP 200)"
    else
        echo "  FAIL  Node didn't get $TEST_ALLOWED through the proxy ('$got'; is NODE_USE_ENV_PROXY=1 in /etc/environment?)"
        return 1
    fi
}

# Hosts the proxy refused, most frequent first: each is a candidate for the allowlist, or a
# sign of something an agent shouldn't have tried. awk instead of head, so the pipe is read to
# the end and pipefail can't report a broken pipe.
cmd_denied() {
    [ -f "$PROXY_LOG" ] || fail "no proxy log yet; run lockdown"
    local refused
    refused="$(grep -o 'refused on filtered domain "[^"]*"' "$PROXY_LOG" || true)"
    [ -n "$refused" ] || { echo "no refused hosts in $PROXY_LOG"; return 0; }
    cut -d'"' -f2 <<<"$refused" | sort | uniq -c | sort -rn | awk -v n="${1:-20}" 'NR <= n'
}

# Maintenance only (re-provisioning needs installer sites): removes the ACL. Incus 6.0 puts ACLs
# on the network, so this opens every instance on the bridge, to the internet and to each other;
# it refuses while more than one is running, unless you confirm that too.
cmd_unlock() {
    [ "${CONFIRM_UNLOCK:-}" = "yes" ] || fail "unlock lets every sandbox connect anywhere until you run lockdown again; run with CONFIRM_UNLOCK=yes"
    local list running
    list="$(incus list --format csv -c n,s)" || fail "couldn't list instances"
    running="$(running_instances "$list")"
    if [ "$(grep -c . <<<"$running" || true)" -gt 1 ] && [ "${CONFIRM_UNLOCK_ALL:-}" != "yes" ]; then
        fail "unlock opens every running instance on $BRIDGE at once: $(tr '\n' ' ' <<<"$running")
Stop the ones you aren't maintaining (incus stop <name>), or run with CONFIRM_UNLOCK_ALL=yes too."
    fi
    incus network unset "$BRIDGE" security.acls
    incus network unset "$BRIDGE" security.acls.default.egress.action
    incus network unset "$BRIDGE" security.acls.default.ingress.action
    echo "unlocked ($(tr '\n' ' ' <<<"$running")): run lockdown when you're done"
}

# Sourced (by the tests), the script only defines its functions.
[[ "${BASH_SOURCE[0]}" == "$0" ]] || return 0

need_root
[ $# -ge 1 ] || { sed -n '2,15p' "$0"; exit 2; }
command="$1"; shift
case "$command" in
    install|lockdown|denied|unlock) "cmd_$command" "$@" ;;
    create|provision|files|images|repos|shell|snapshot|restore|status)
        load_product "${1:-}"; shift
        "cmd_$command" "$@" ;;
    *) fail "unknown command: $command (install lockdown denied unlock; create provision files images repos shell snapshot restore status <product>)" ;;
esac
