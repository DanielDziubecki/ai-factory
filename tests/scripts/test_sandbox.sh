#!/usr/bin/env bash
# Sourced by run.sh. Each test runs in a subshell that sources scripts/sandbox.sh with fixture
# folders in place of the real products and allowlist.
# shellcheck disable=SC2329,SC2016  # t_* run by name through check/refuses; single-quoted code runs via eval

FIX="$TMP/sandbox"
mkdir -p "$FIX/products" "$FIX/factory"

sb() { (
    # shellcheck source=/dev/null
    source "$ROOT/scripts/sandbox.sh"
    # shellcheck disable=SC2034  # read by the sourced functions
    BASE_ALLOWLIST="$FIX/allowlist.txt"
    # shellcheck disable=SC2034
    PRODUCTS="$FIX/products"
    "$@"
); }
product() { mkdir -p "$FIX/products/$1"; printf '%b' "$2" > "$FIX/products/$1/sandbox.env"; }

# Codex review: a last line without a newline was silently dropped
product nonl 'MEMORY=4GiB\nREPOS="o/a o/b"'
t_last_line_kept() { [ "$(sb eval 'load_product nonl; echo "$MEMORY ${REPOS[*]}"')" = "4GiB o/a o/b" ]; }
check "sandbox.env: a last line without a newline is kept" t_last_line_kept

printf 'github.com\napi.nuget.org' > "$FIX/allowlist.txt"
t_last_host_kept() { [ "$(sb allowlist | tr '\n' ' ')" = "api.nuget.org github.com " ]; }
check "allowlist: a last host without a newline is kept" t_last_host_kept

# Codex review: REPOS accepted .. and a leading -
product dots 'REPOS="o/.."\n';     refuses "REPOS refuses o/.." sb load_product dots
product dot 'REPOS="o/."\n';       refuses "REPOS refuses o/." sb load_product dot
product opt 'REPOS="o/-x"\n';      refuses "REPOS refuses a name starting with -" sb load_product opt
product optown 'REPOS="-o/x"\n';   refuses "REPOS refuses an owner starting with -" sb load_product optown
product deep 'REPOS="o/x/y"\n';    refuses "REPOS refuses owner/name/extra" sb load_product deep
product twice 'REPOS="a/app b/app"\n'; refuses "REPOS refuses two repos with one name (same folder)" sb load_product twice
product good 'REPOS="DanielDziubecki/shop dd-1/a.b_c-d"\nMEMORY=6GiB\n'
check "REPOS accepts plain owner/name pairs" sb load_product good

# unchanged behavior, kept under test
product inject 'REPOS=x/y;touch /tmp/pwned\n'; refuses "sandbox.env with shell syntax is refused" sb load_product inject
product badkey 'PATH=/tmp\n';                 refuses "sandbox.env with an unknown key is refused" sb load_product badkey
product mvp 'REPOS="a/app"\nSTAGE="mvp"\n';   check   "STAGE=mvp is accepted (ADR-097)" sb load_product mvp
product badstage 'REPOS="a/app"\nSTAGE=beta\n'; refuses "STAGE other than mvp or production is refused" sb load_product badstage
product ahead 'REPOS="a/app"\nPLAN_AHEAD="yes"\n';   check   "PLAN_AHEAD=yes is accepted (ADR-104)" sb load_product ahead
product badahead 'REPOS="a/app"\nPLAN_AHEAD=soon\n'; refuses "PLAN_AHEAD other than yes or no is refused" sb load_product badahead
product quick 'REPOS="a/app"\nCHECK_BEFORE_CI="make restore build"\n';   check   "CHECK_BEFORE_CI is accepted (ADR-153)" sb load_product quick
product badquick 'REPOS="a/app"\nCHECK_BEFORE_CI="make build; id"\n'; refuses "CHECK_BEFORE_CI with shell characters is refused" sb load_product badquick
refuses "product names with .. are refused" sb load_product '../x'
printf '.*\n' > "$FIX/allowlist.txt";         refuses "allowlist line .* is refused" sb allowlist
printf 'a.com|b.com\n' > "$FIX/allowlist.txt"; refuses "allowlist line with | is refused" sb allowlist

# Codex review: status printed "0 0" for an empty filter
: > "$FIX/empty"; printf 'a\nb\n' > "$FIX/two"
t_count() { [ "$(sb count_lines "$FIX/empty")" = "0" ] && [ "$(sb count_lines "$FIX/two")" = "2" ] && [ "$(sb count_lines "$FIX/missing")" = "0" ]; }
check "count_lines prints one number, 0 for empty or missing" t_count

# the old blanket rule is recognized, the narrow ones aren't
t_open_rule() {
    sb has_open_bridge_rule "ufw allow in on incusbr0 comment 'Incus sandbox: DHCP and DNS'" \
        && ! sb has_open_bridge_rule "ufw allow in on incusbr0 to any port 67 proto udp comment 'Incus sandbox: DHCP'"
}
check "the old rule allowing every port from the bridge is recognized" t_open_rule

# Codex review: any curl failure counted as "refused by the proxy"
check "proxy refusal: curl 56 with the proxy's 403" sb proxy_refused 56 "curl: (56) CONNECT tunnel failed, response 403"
refuses "a DNS failure is not a proxy refusal" sb proxy_refused 6 "curl: (6) Could not resolve host: example.com"
refuses "a timeout is not a proxy refusal" sb proxy_refused 28 "curl: (28) Connection timed out"

# Codex review: unlock opened every instance on the bridge without saying so
t_running() { [ "$(sb running_instances $'shop,RUNNING\nblog,STOPPED\nlab,RUNNING' | tr '\n' ' ')" = "shop lab " ]; }
check "running_instances lists only running ones" t_running

# Codex review: lockdown replaced the agent's Docker config, and wrote through symlinks
t_merge_keeps() {
    local cfg="$FIX/docker.json"
    printf '{"auths": {"ghcr.io": {"auth": "x"}}, "credsStore": "pass"}\n' > "$cfg"
    sb eval 'python3 -c "$DOCKER_MERGE_PY" "$cfg" http://10.0.0.1:8888'
    python3 - "$cfg" <<'PY'
import json, sys
c = json.load(open(sys.argv[1]))
assert c["auths"] == {"ghcr.io": {"auth": "x"}}, c
assert c["credsStore"] == "pass", c
assert c["proxies"]["default"]["httpsProxy"] == "http://10.0.0.1:8888", c
PY
}
check "Docker config: the proxy is merged, logins and helpers kept" t_merge_keeps
t_merge_symlink() {
    local target="$FIX/target" link="$FIX/link.json"
    echo "precious" > "$target"; ln -sf "$target" "$link"
    sb eval 'python3 -c "$DOCKER_MERGE_PY" "$link" http://10.0.0.1:8888'
    [ "$(cat "$target")" = "precious" ] && [ ! -L "$link" ] && grep -q httpsProxy "$link"
}
check "Docker config: a symlink is replaced, its target untouched" t_merge_symlink

# ADR-016: the disk limit per sandbox, and a pool that leaves the VPS room
product disk 'DISK=30GiB\n'
t_disk_read() { [ "$(sb eval 'load_product disk; echo "$DISK"')" = "30GiB" ]; }
check "DISK is read from sandbox.env" t_disk_read
t_disk_default() { [ "$(sb eval 'load_product good; echo "$DISK"')" = "20GiB" ]; }
check "DISK defaults to 20GiB" t_disk_default
product diskmib 'DISK=500MiB\n'; refuses "DISK in MiB is refused (whole GiB only)" sb load_product diskmib
product diskbad 'DISK=lots\n';    refuses "DISK that isn't a size is refused" sb load_product diskbad
check "an 80 GiB pool fits in 200 GiB free, keeping 15" sb pool_fits 80 200 15
refuses "an 80 GiB pool doesn't fit in 90 GiB free (only 10 left)" sb pool_fits 80 90 15
refuses "a 0 GiB pool is refused" sb pool_fits 0 200 15
t_gib() { [ "$(sb gib 80GiB)" = "80" ]; }
check "gib reads 80GiB as 80" t_gib
refuses "gib refuses 80GB" sb gib 80GB

# The factory's setup files were owned by the agent: incus file push kept dev's uid 1001 from the
# VPS, which is the agent's inside. They must be root's, so the agent can't change them.
t_every_push_root() {
    local pushes
    pushes="$(grep -E '^[[:space:]]*incus file push' "$ROOT/scripts/sandbox.sh")"
    [ -n "$pushes" ] && ! grep -v -- '--uid 0 --gid 0' <<<"$pushes"
}
check "every incus file push sets owner root (--uid 0 --gid 0)" t_every_push_root
# a fake incus and inside record the calls; stat answers with the owners in $FIX/owners
fake_push='
    incus() { echo "incus $*" >> "$FIX/calls"; }
    inside() { echo "inside $*" >> "$FIX/calls"; case "$*" in *"%a %n"*) cat "$FIX/modes" ;; stat*) cat "$FIX/owners" ;; esac; }
    NAME=shop'
t_push_files() {
    : > "$FIX/calls"
    printf '0:0 /opt/factory\n0:0 /opt/factory/scripts/logins.sh\n' > "$FIX/owners"
    printf '755 /opt/factory\n755 /opt/factory/scripts/logins.sh\n' > "$FIX/modes"
    sb eval "$fake_push; push_factory_files" || return 1
    # old copies removed before the new ones are pushed, and both pushes give owner root
    [ "$(grep -n 'rm -f' "$FIX/calls" | cut -d: -f1)" -lt "$(grep -n 'file push' "$FIX/calls" | head -n 1 | cut -d: -f1)" ] \
        && grep -q 'rm -f /opt/factory/scripts/logins.sh /opt/factory/scripts/pi-setup.sh /opt/factory/factory/pi-packages.txt' "$FIX/calls" \
        && [ "$(grep -c 'file push --uid 0 --gid 0' "$FIX/calls")" = "2" ]
}
check "factory files: old copies removed, new ones pushed as root" t_push_files
t_push_agent_owned() {
    : > "$FIX/calls"
    printf '0:0 /opt/factory\n1001:1001 /opt/factory/scripts/logins.sh\n' > "$FIX/owners"
    printf '755 /opt/factory\n755 /opt/factory/scripts/logins.sh\n' > "$FIX/modes"
    sb eval "$fake_push; push_factory_files"
}
refuses "factory files: a file left owned by the agent is refused" t_push_agent_owned
check "all_root_owned: every line 0:0" sb all_root_owned $'0:0 /opt/factory\n0:0 /opt/factory/scripts/logins.sh'
refuses "all_root_owned: one line owned by uid 1001" sb all_root_owned $'0:0 /opt/factory\n1001:1001 /opt/factory/scripts/logins.sh'
refuses "all_root_owned: no output at all" sb all_root_owned ""
refuses "all_root_owned: root user, other group" sb all_root_owned '0:1001 /opt/factory/factory/pi-packages.txt'

# owned by root isn't enough: mode 666 on a root-owned file still lets the agent change it
t_push_world_writable() {
    : > "$FIX/calls"
    printf '0:0 /opt/factory\n0:0 /opt/factory/scripts/logins.sh\n' > "$FIX/owners"
    printf '755 /opt/factory\n666 /opt/factory/scripts/logins.sh\n' > "$FIX/modes"
    sb eval "$fake_push; push_factory_files"
}
refuses "factory files: a root-owned file writable by others is refused" t_push_world_writable
check "none_writable_by_others: 755 and 644 pass" sb none_writable_by_others $'755 /opt/factory\n644 /opt/factory/factory/pi-packages.txt'
refuses "none_writable_by_others: group-writable 775 fails" sb none_writable_by_others '775 /opt/factory/scripts/logins.sh'
refuses "none_writable_by_others: no output fails" sb none_writable_by_others ""
t_restore_fixes() { sed -n '/^cmd_restore()/,/^}/p' "$ROOT/scripts/sandbox.sh" | grep -q 'push_factory_files'; }
check "restore puts the factory's files right (old snapshots hold agent-owned copies)" t_restore_fixes

# The first planner run: the pi-claude-code relay (Node https) ignored HTTPS_PROXY, connected
# directly and got ECONNREFUSED from the ACL. Node uses *_PROXY only with NODE_USE_ENV_PROXY=1.
t_env_rewrite() {
    local f="$FIX/environment"
    printf 'PATH="/usr/bin"\nhttps_proxy=http://old:1\nNODE_USE_ENV_PROXY=0\n' > "$f"
    sb rewrite_environment "$f" http://10.0.0.1:8888 && sb rewrite_environment "$f" http://10.0.0.1:8888 || return 1
    grep -qx 'PATH="/usr/bin"' "$f" \
        && [ "$(grep -c '^NODE_USE_ENV_PROXY=' "$f")" = "1" ] && grep -qx 'NODE_USE_ENV_PROXY=1' "$f" \
        && [ "$(grep -c '^HTTPS_PROXY=' "$f")" = "1" ] && grep -qx 'https_proxy=http://10.0.0.1:8888' "$f" \
        && ! grep -q 'old:1' "$f"
}
check "/etc/environment: proxy and NODE_USE_ENV_PROXY=1 set once, other lines kept, run twice" t_env_rewrite
t_env_pushed() { sed -n '/^proxy_inside()/,/^}/p' "$ROOT/scripts/sandbox.sh" | grep -q 'rewrite_environment /etc/environment'; }
check "lockdown writes /etc/environment with rewrite_environment" t_env_pushed
# a fake inside answers like Node in the sandbox
fake_node='TEST_ALLOWED=api.nuget.org; inside() { case "$*" in "command -v node"*) return 0 ;; *node*) echo "$NODE_SAYS" ;; esac; }'
check "self-test: Node through the proxy (HTTP 200) passes" sb eval "$fake_node; NODE_SAYS=200; node_check"
refuses "self-test: Node refused by the ACL (ECONNREFUSED) fails" sb eval "$fake_node; NODE_SAYS=ECONNREFUSED; node_check"
check "self-test: no node in the sandbox skips the check" sb eval 'inside() { return 1; }; node_check'
t_selftest_runs_node() { sed -n '/^selftest()/,/^}/p' "$ROOT/scripts/sandbox.sh" | grep -q 'node_check'; }
check "the lockdown self-test runs the Node check" t_selftest_runs_node

# The first developer run: Docker inside the sandbox couldn't start a container (runc and
# net.ipv4.ip_unprivileged_port_start) under Ubuntu's Incus 6.0.0; the fix is in 6.0.6.
check "nesting fix: Zabbly's 1:6.0.7 with a build suffix has it" sb nesting_fixed 1:6.0.7-ubuntu24.04-202611302340
check "nesting fix: 6.0.6 has it" sb nesting_fixed 6.0.6
check "nesting fix: 6.19 and 7.0 have it" sb eval 'nesting_fixed 6.19.0 && nesting_fixed 1:7.0.1-x'
refuses "nesting fix: Ubuntu's 6.0.0-1ubuntu0.3 lacks it" sb nesting_fixed 6.0.0-1ubuntu0.3
refuses "nesting fix: 6.0.5 lacks it" sb nesting_fixed 6.0.5
refuses "nesting fix: 6.18 lacks it" sb nesting_fixed 6.18.0
refuses "nesting fix: no version lacks it" sb nesting_fixed ""
# gpg --with-colons: the primary key's fingerprint, never a subkey's
# shellcheck disable=SC2034  # read by the eval'd checks below
colons=$'pub:-:3072:1:82CC8797C838DCFD:1692806400:1913155200::-:\nfpr:::::::::4EFC590696CB15B87C73A3AD82CC8797C838DCFD:\nuid:-::::1692806400::X::Zabbly Kernel Builds::::::::::0:\nsub:-:3072:1:731011EA14FBF651:1692806400:1913155200:::::e::::::23:\nfpr:::::::::877E84F1CA4E4C095F3044D0731011EA14FBF651:'
check "key fingerprint: the primary key's" eval '[ "$(sb key_fingerprint "$colons")" = 4EFC590696CB15B87C73A3AD82CC8797C838DCFD ]'
check "key fingerprint: only a subkey gives none" eval '[ -z "$(sb key_fingerprint "${colons#*uid}")" ]'
check "install pins Zabbly's key fingerprint" eval 'grep -qx "ZABBLY_FPR=\"4EFC590696CB15B87C73A3AD82CC8797C838DCFD\"" "$ROOT/scripts/sandbox.sh"'
t_zabbly_sources() {
    local s; s="$(sb zabbly_sources noble amd64)"
    grep -qx 'URIs: https://pkgs.zabbly.com/incus/lts-6.0' <<<"$s" && grep -qx 'Suites: noble' <<<"$s" \
        && grep -qx 'Architectures: amd64' <<<"$s" && grep -qx 'Signed-By: /etc/apt/keyrings/zabbly.asc' <<<"$s"
}
check "apt source: Zabbly's 6.0 LTS line, signed by the pinned key only" t_zabbly_sources
t_install_upgrades() { sed -n '/^cmd_install()/,/^}/p' "$ROOT/scripts/sandbox.sh" | grep -q 'nesting_fixed "$after" || fail'; }
check "install fails when the installed Incus still lacks the fix" t_install_upgrades

# ---------- provision on a locked network (ADR-068) ----------

printf 'github.com\napi.nuget.org\n' > "$FIX/allowlist.txt"
printf '# installers\nget.docker.com\ngithub.com\n' > "$FIX/provision.txt"
t_read_hosts_merges() { [ "$(sb read_hosts "$FIX/allowlist.txt" "$FIX/provision.txt" | tr '\n' ' ')" = "api.nuget.org get.docker.com github.com " ]; }
check "read_hosts: several files give each host once, sorted" t_read_hosts_merges
printf 'get.docker.com/x\n' > "$FIX/bad-provision.txt"
refuses "a provision allowlist line that isn't a plain host is refused" sb read_hosts "$FIX/bad-provision.txt"
t_real_provision_list() {
    local hosts
    hosts="$(sb read_hosts "$ROOT/factory/sandbox/provision-allowlist.txt")" || return 1
    for h in get.docker.com download.docker.com deb.nodesource.com dot.net builds.dotnet.microsoft.com downloads.claude.ai releases.herdr.dev; do
        grep -qx "$h" <<<"$hosts" || return 1
    done
}
check "the installers' hosts in provision-allowlist.txt are plain hosts, every installer's included" t_real_provision_list
t_installers_not_for_agents() { ! sb eval "BASE_ALLOWLIST=\"$ROOT/factory/sandbox/allowlist.txt\"; allowlist" | grep -qxE 'get\.docker\.com|deb\.nodesource\.com|releases\.herdr\.dev'; }
check "the installers' hosts are not on the agents' allowlist" t_installers_not_for_agents
t_write_filter() { sb eval "PROXY_FILTER=\"$FIX/filter\"; write_filter \$'get.docker.com\ngithub.com'" && [ "$(tr '\n' ' ' < "$FIX/filter")" = '^get\.docker\.com$ ^github\.com$ ' ]; }
check "write_filter: each host becomes one exact, escaped pattern" t_write_filter

# a fake VPS: Incus says the network is locked, and the calls go to $FIX/calls in order
fake_locked='
    PROXY_FILTER="$FIX/filter"; PROVISION_ALLOWLIST="$FIX/provision.txt"
    incus() { echo "incus $*" >> "$FIX/calls"; case "$*" in "network get incusbr0 security.acls") echo sandbox-egress ;; "network get incusbr0 ipv4.address") echo 10.0.0.1/24 ;; "config get shop user.factory.product") echo shop ;; "info shop") return 0 ;; esac; }
    systemctl() { echo "systemctl $* [$(tr "\n" " " < "$FIX/filter")]" >> "$FIX/calls"; }
    inside() { echo "inside $*" >> "$FIX/calls"; case "$*" in "id -nG"*) return 1 ;; esac; }
    proxy_inside() { echo "proxy_inside $*" >> "$FIX/calls"; }
    push_factory_files() { echo "push_factory_files" >> "$FIX/calls"; }
    selftest() { echo "selftest $*" >> "$FIX/calls"; }
    exists() { return 0; }
    NAME=shop'
t_provision_locked() {
    : > "$FIX/calls"
    sb eval "$fake_locked; cmd_provision" >/dev/null || return 1
    local c="$FIX/calls" open close test
    # the installers join the filter first, the proxy settings go in, the sandbox waits for the proxy
    open="$(grep -n 'systemctl restart tinyproxy \[.*get\\.docker\\.com' "$c" | head -n 1 | cut -d: -f1)"
    close="$(grep -n 'systemctl restart tinyproxy \[' "$c" | grep -v 'get\\.docker' | head -n 1 | cut -d: -f1)"
    test="$(grep -n '^selftest http://10.0.0.1:8888' "$c" | cut -d: -f1)"
    [ -n "$open" ] && [ -n "$close" ] && [ -n "$test" ] \
        && [ "$open" -lt "$(grep -n '^proxy_inside' "$c" | head -n 1 | cut -d: -f1)" ] \
        && grep -q '/dev/tcp/10.0.0.1/8888' "$c" && ! grep -q '/dev/tcp/github.com' "$c" \
        && [ "$(grep -c '^proxy_inside http://10.0.0.1:8888' "$c")" = "2" ] \
        && [ "$close" -gt "$(grep -n '^push_factory_files' "$c" | cut -d: -f1)" ] && [ "$close" -lt "$test" ]
}
check "provision on a locked network: through the proxy, installers allowed only until its self-test" t_provision_locked
t_provision_fail_closes() {
    : > "$FIX/calls"
    # a step fails (fail exits, as every failure in the script does): the exit still restores the filter
    sb eval "$fake_locked; push_factory_files() { fail boom; }; cmd_provision" >/dev/null 2>&1 && return 1
    [ "$(tr '\n' ' ' < "$FIX/filter")" = '^api\.nuget\.org$ ^github\.com$ ' ] \
        && [ "$(tail -n 1 "$FIX/calls")" = 'systemctl restart tinyproxy [^api\.nuget\.org$ ^github\.com$ ]' ]
}
check "provision on a locked network that fails still takes the installers out of the proxy" t_provision_fail_closes
t_provision_unlocked() {
    : > "$FIX/calls"
    sb eval "$fake_locked; incus() { echo \"incus \$*\" >> \"\$FIX/calls\"; case \"\$*\" in \"config get shop user.factory.product\") echo shop ;; esac; }; cmd_provision" >/dev/null || return 1
    grep -q '/dev/tcp/github.com/443' "$FIX/calls" && ! grep -qE '^(systemctl|proxy_inside|selftest)' "$FIX/calls"
}
check "provision on an open network connects directly and leaves the proxy alone" t_provision_unlocked

# 2026-12-29: after a reboot tinyproxy started before Incus had made the bridge, failed once and stayed down (ADR-177)
t_proxy_unit() {
    : > "$FIX/calls"
    sb eval "PROXY_UNIT=\"$FIX/unit.d/bridge.conf\"; systemctl() { echo \"systemctl \$*\" >> \"$FIX/calls\"; }; install_proxy_unit 10.0.0.1 && install_proxy_unit 10.0.0.2" || return 1
    local u="$FIX/unit.d/bridge.conf"
    # incus-startup ends once the daemon is ready; the address is this network's own, written once
    grep -qx 'After=incus.service incus-startup.service' "$u" && grep -qx 'Restart=on-failure' "$u" \
        && grep -qx 'StartLimitIntervalSec=0' "$u" && [ "$(grep -c '^ExecStartPre=.*incusbr0.*" 10\.0\.0\.2/"' "$u")" = 1 ] \
        && ! grep -q '10\.0\.0\.1' "$u" && [ "$(grep -c '^systemctl daemon-reload$' "$FIX/calls")" = 2 ]
}
check "the proxy's unit waits for the bridge's address and restarts after a failure" t_proxy_unit
t_proxy_waits() {
    # the unit's own wait, run with an ip that has the address only on the third call
    local wait; wait="$(sb proxy_unit 10.0.0.1 | sed -n "s/^ExecStartPre=\/bin\/sh -c '\(.*\)'$/\1/p")"
    [ -n "$wait" ] || return 1
    mkdir -p "$FIX/bin"; : > "$FIX/ips"
    printf '#!/bin/sh\necho x >> "%s"\n[ "$(grep -c x "%s")" -ge 3 ] || { echo "4: incusbr0 inet 10.0.0.10/24"; exit 0; }\necho "4: incusbr0    inet 10.0.0.1/24 scope global"\n' "$FIX/ips" "$FIX/ips" > "$FIX/bin/ip"
    printf '#!/bin/sh\n' > "$FIX/bin/sleep"
    chmod +x "$FIX/bin/ip" "$FIX/bin/sleep"
    PATH="$FIX/bin:$PATH" timeout 20 sh -c "$wait" && [ "$(grep -c x "$FIX/ips")" = 3 ]
}
check "the proxy's start waits until the bridge has exactly that address" t_proxy_waits
t_lockdown_installs_unit() {
    local body; body="$(sed -n '/^cmd_lockdown()/,/^}/p' "$ROOT/scripts/sandbox.sh")"
    [ "$(grep -n 'install_proxy_unit "$ip"' <<<"$body" | cut -d: -f1)" -lt "$(grep -n 'systemctl restart tinyproxy' <<<"$body" | cut -d: -f1)" ]
}
check "lockdown installs the proxy's unit before it restarts the proxy" t_lockdown_installs_unit

# Docker's start limit is cleared before each restart, and a Docker that stays down fails loudly
t_docker_restart() {
    local up down
    up="$(sb eval 'systemctl() { echo "$*"; }; eval "$DOCKER_RESTART"; echo "rc=$?"' | tr '\n' '|')"
    down="$(sb eval 'systemctl() { echo "$*"; [ "$1" != is-active ]; }; eval "$DOCKER_RESTART"; echo "rc=$?"' | tail -n 1)"
    [ "$up" = "reset-failed docker.service docker.socket|restart docker|is-active --quiet docker|rc=0|" ] && [ "$down" = "rc=1" ]
}
check "Docker's start limit is cleared before a restart, and one that stays down fails" t_docker_restart

# household's first designer run crashed: its sandbox had no Playwright image, a step by hand in SETUP.md.
# A fake VPS Docker ($VPS_ID: what the tag is there, empty for none) and a sandbox whose Docker holds $FIX/held
fake_images='
    NAME=shop; exists() { return 0; }
    incus() { case "$1" in config) echo shop ;; exec) cat >/dev/null; echo "load $*" >> "$FIX/calls"; echo "$LOADS" >> "$FIX/held" ;; esac; }
    docker() { echo "vps docker $*" >> "$FIX/calls"; case "$1 $2" in
        "image inspect") [ -n "$VPS_ID" ] || return 1; echo "$VPS_ID" ;; "pull -q") VPS_ID="$PULLS"; [ -n "$PULLS" ] ;; esac; }
    inside() { echo "inside $*" >> "$FIX/calls"; case "$*" in
        *"docker pull"*) [ "${HUB:-up}" = up ] ;; *"$SCREENSHOT_IMAGE_ID"*) grep -q "$SCREENSHOT_IMAGE_ID" "$FIX/held" ;; esac; }
    VPS_ID="$SCREENSHOT_IMAGE_ID"; PULLS=""; LOADS="$SCREENSHOT_IMAGE_ID"'
images() { : > "$FIX/calls"; : > "$FIX/held"; sb eval "$fake_images; $1; cmd_images"; }
t_images_loaded() {
    images : && grep -q '^vps docker save mcr.microsoft.com/playwright:v1.66.0-noble$' "$FIX/calls" \
        && grep -q '^load exec shop -- docker load$' "$FIX/calls" && ! grep -q '^vps docker pull' "$FIX/calls" \
        && grep -q '^inside .*docker pull -q zricethezav/gitleaks@sha256:' "$FIX/calls"
}
check "images: the screenshots' image comes from the VPS, the scan's from Docker Hub" t_images_loaded
t_images_pulled() { images 'VPS_ID=""; PULLS="$SCREENSHOT_IMAGE_ID"' && grep -q '^vps docker pull -q mcr' "$FIX/calls" && grep -q '^load ' "$FIX/calls"; }
check "images: a VPS without the screenshots' image pulls it first" t_images_pulled
t_images_kept() { images 'echo "$SCREENSHOT_IMAGE_ID" > "$FIX/held"' && ! grep -qE '^(vps docker|load)' "$FIX/calls"; }
check "images: one that is there already isn't loaded again" t_images_kept
t_images_moved() { images 'VPS_ID=sha256:other'; }
refuses "images: a tag that isn't the pinned image is refused" t_images_moved
t_images_moved_stays_out() { ( t_images_moved ) || ! grep -q '^load ' "$FIX/calls"; }
check "images: and it never reaches the sandbox" t_images_moved_stays_out
refuses "images: a pull that fails on the VPS fails" images 'VPS_ID=""'
refuses "images: a load that left another image fails" images 'LOADS=sha256:other'
refuses "images: a scan image that can't be pulled fails" images 'HUB=down'
t_provision_images() {
    : > "$FIX/calls"
    sb eval "$fake_locked; push_images() { echo push_images >> \"\$FIX/calls\"; }; cmd_provision" >/dev/null || return 1
    local at; at="$(grep -n '^push_images' "$FIX/calls" | cut -d: -f1)"
    [ "$at" -gt "$(grep -n '^selftest' "$FIX/calls" | cut -d: -f1)" ] \
        && [ "$at" -lt "$(grep -n '^incus snapshot create shop clean' "$FIX/calls" | cut -d: -f1)" ]
}
check "provision puts the images in after its self-test and before the clean snapshot" t_provision_images
