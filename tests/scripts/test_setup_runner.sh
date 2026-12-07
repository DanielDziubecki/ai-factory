#!/usr/bin/env bash
# Sourced by run.sh. Tests scripts/setup-runner.sh without GitHub, systemd or a download.
# shellcheck disable=SC2329,SC2016  # t_* run by name through check/refuses; a planted $(...) stays literal

sr() { (
    # shellcheck source=/dev/null
    source "$ROOT/scripts/setup-runner.sh"
    "$@"
); }

check "product name job-radar is valid" sr valid_product job-radar
refuses "product name with .. is refused" sr valid_product ../x
check "a registration token is recognised" sr valid_reg_token AABCDEFGHIJKLMNOPQRSTUVWXYZ12
refuses "a token with a space is refused" sr valid_reg_token 'AABCDEFGHIJ KLMNOPQRSTUVWXYZ'
refuses "a token with a quote is refused" sr valid_reg_token 'AABCDEFGHIJKLMNOPQRSTUVW"XYZ'
refuses "an empty token is refused" sr valid_reg_token ''

t_repo() { [ "$(sr product_repo job-radar)" = "DanielDziubecki/job-radar" ]; }
check "the runner's repo is the product's first REPOS entry" t_repo
refuses "an unregistered product has no repo" sr product_repo no-such-product

t_repo_not_run() {
    local root="$TMP/runner-root"; mkdir -p "$root/products/evil" "$root/scripts"
    cp "$ROOT/scripts/setup-runner.sh" "$root/scripts/"
    printf 'REPOS="$(touch %s/pwned) x/y"\n' "$TMP" > "$root/products/evil/sandbox.env"
    # shellcheck source=/dev/null
    ! ( source "$root/scripts/setup-runner.sh"; product_repo evil ) && [ ! -e "$TMP/pwned" ]
}
check "sandbox.env is read as data: a command in REPOS is refused, never run" t_repo_not_run

t_names() {
    [ "$(sr runner_name job-radar)" = "factory-job-radar" ] \
        && [ "$(HOME=/home/dev sr runner_dir job-radar)" = "/home/dev/actions-runner-job-radar" ]
}
check "the runner is factory-<product> in ~/actions-runner-<product>" t_names

t_url() { sr tarball_url | grep -qx 'https://github.com/actions/runner/releases/download/v[0-9.]*/actions-runner-linux-x64-[0-9.]*\.tar\.gz'; }
check "the download is the pinned linux-x64 release on github.com" t_url
t_pin() { grep -Eq '^RUNNER_SHA256="[0-9a-f]{64}"$' "$ROOT/scripts/setup-runner.sh"; }
check "the SHA256 pin is 64 hex characters" t_pin

t_sha() {
    printf 'runner' > "$TMP/runner.tgz"
    local good; good="$(sha256sum "$TMP/runner.tgz" | cut -d' ' -f1)"
    local bad; bad="$(printf '%s' "$good" | tr '0-9a-f' '1-9a-f0')"   # every character changed
    sr sha_matches "$TMP/runner.tgz" "$good" && ! sr sha_matches "$TMP/runner.tgz" "$bad"
}
check "a download is accepted only with the pinned SHA256" t_sha

t_service() {
    local line; line="$(sr service_lines /home/dev/actions-runner-job-radar)"
    [ "$line" = "cd /home/dev/actions-runner-job-radar && sudo ./svc.sh install $(id -un) && sudo ./svc.sh start" ]
}
check "the sudo lines install the service as the current user" t_service

t_unit() {
    mkdir -p "$TMP/rd"; printf 'actions.runner.o-r.factory-x.service\n' > "$TMP/rd/.service"
    [ "$(sr service_unit "$TMP/rd")" = "actions.runner.o-r.factory-x.service" ] && ! sr service_unit "$TMP/none"
}
check "the service unit is read from the runner's .service file" t_unit

refuses "an unknown option is refused" bash "$ROOT/scripts/setup-runner.sh" job-radar --force
refuses "a bad product name is refused" bash "$ROOT/scripts/setup-runner.sh" '../x'
