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

# The job-radar sandbox report: incus file push kept the VPS owner's uid (dev = 1001 = agent), so
# the agent owned the factory's files. The check after the push must catch that.
OKSTAT="0:0 755 /opt/factory/scripts/logins.sh
0:0 755 /opt/factory/scripts/pi-setup.sh
0:0 644 /opt/factory/factory/pi-packages.txt"
check "factory files owned by root with their modes pass" sb factory_files_ok "$OKSTAT"
refuses "a factory file owned by uid 1001 (the agent) fails" sb factory_files_ok "${OKSTAT/0:0 755 \/opt\/factory\/scripts\/logins.sh/1001:1001 755 /opt/factory/scripts/logins.sh}"
refuses "a factory file writable by others fails" sb factory_files_ok "${OKSTAT/0:0 644/0:0 666}"
refuses "an empty stat result fails" sb factory_files_ok ""
