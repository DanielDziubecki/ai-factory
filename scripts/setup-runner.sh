#!/usr/bin/env bash
# Registers the `factory` self-hosted runner for one product's repo, on the VPS, as dev, outside
# every sandbox (ADR-017). It runs the product repo's factory-commands.yml (and later the stages).
# Run it as dev, from the ai-factory folder; it uses no sudo and prints the two lines that need it:
#   bash scripts/setup-runner.sh <product>            # does whatever isn't done yet; safe to run again
#   bash scripts/setup-runner.sh <product> --check    # only shows what is done
#
# What it does:
#  1. downloads the pinned GitHub Actions runner into ~/actions-runner-<product> and checks its
#     SHA256 against the one pinned below (from the release on GitHub)
#  2. registers it on the product's main repo (products/<product>/sandbox.env), named
#     factory-<product>, label `factory`. It asks for the registration token (not shown): on
#     GitHub, the product repo → Settings → Actions → Runners → New self-hosted runner, the value
#     after --token (valid for one hour). The token goes to the runner through its environment.
#  3. shows the sudo lines that install and start it as a systemd service running as dev
#  4. shows what the repo still needs: the FACTORY_HUMANS variable and the workflow
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
# Pinned: GitHub's release v2.338.2, asset actions-runner-linux-x64-2.338.2.tar.gz (its digest on
# the release). The runner updates itself afterwards; a new pin only matters for new installs.
RUNNER_VERSION="2.338.2"
RUNNER_SHA256="baebf204307bac6193480852732f0aba2ae97b6c5597c244f4d5558390147c40"
RUNNER_LABEL="factory"

say() { printf '\n== %s\n' "$*"; }
ok() { printf '  ok    %s\n' "$*"; }
todo() { printf '  todo  %s\n' "$*"; }
warn() { printf '  WARN  %s\n' "$*" >&2; }
fail() { echo "  FAIL  $*" >&2; exit 1; }

# ---------- pure helpers (tested in tests/scripts/test_setup_runner.sh) ----------

valid_product() { [[ "$1" =~ ^[a-z][a-z0-9-]{1,30}$ ]]; }
# A runner registration token: letters and digits only (it goes into the runner's environment).
valid_reg_token() { [[ "$1" =~ ^[A-Za-z0-9]{20,100}$ ]]; }
valid_repo() { [[ "$1" =~ ^[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?/[A-Za-z0-9_.][A-Za-z0-9_.-]*$ ]]; }

# The product's main repo: the first of REPOS in its sandbox.env, read as data (never sourced).
product_repo() {
    local file="$ROOT/products/$1/sandbox.env" first _
    [ -f "$file" ] || return 1
    read -r first _ <<<"$(sed -n 's/^REPOS=//p' "$file" | tail -n1 | tr -d '"')"
    [ -n "${first:-}" ] && valid_repo "$first" && printf '%s\n' "$first"
}

runner_dir() { printf '%s/actions-runner-%s\n' "$HOME" "$1"; }
runner_name() { printf 'factory-%s\n' "$1"; }
tarball_name() { printf 'actions-runner-linux-x64-%s.tar.gz\n' "$RUNNER_VERSION"; }
tarball_url() { printf 'https://github.com/actions/runner/releases/download/v%s/%s\n' "$RUNNER_VERSION" "$(tarball_name)"; }

# sha_matches <file> <sha256>: the file's SHA256 is exactly the given one
sha_matches() { [ "$(sha256sum "$1" | cut -d' ' -f1)" = "$2" ]; }

# The lines dev runs with sudo to install and start the service, for runner folder $1.
service_lines() {
    printf 'cd %s && sudo ./svc.sh install %s && sudo ./svc.sh start\n' "$1" "$(id -un)"
}

# The systemd unit svc.sh installed, or nothing.
service_unit() { [ -f "$1/.service" ] && head -n1 "$1/.service"; }

# ---------- steps ----------

step_download() {
    local dir=$1 tmp
    say "1. the runner (v$RUNNER_VERSION) in $dir"
    if [ -x "$dir/config.sh" ]; then ok "unpacked"; return 0; fi
    [ "$CHECK" -eq 0 ] || { todo "not downloaded"; return 0; }
    tmp="$(mktemp -d)"
    curl -fsSL -o "$tmp/$(tarball_name)" "$(tarball_url)" || { rm -rf "$tmp"; fail "the download failed"; }
    sha_matches "$tmp/$(tarball_name)" "$RUNNER_SHA256" || { rm -rf "$tmp"; fail "the SHA256 doesn't match the pinned one: not unpacked"; }
    ok "SHA256 matches the pin"
    ( umask 077; mkdir -p "$dir" )
    tar -xzf "$tmp/$(tarball_name)" -C "$dir"
    rm -rf "$tmp"
    ok "unpacked"
}

step_register() {
    local dir=$1 repo=$2 name=$3 token
    say "2. registered on $repo as $name, label $RUNNER_LABEL"
    if [ -f "$dir/.runner" ]; then ok "registered"; return 0; fi
    [ "$CHECK" -eq 0 ] || { todo "not registered"; return 0; }
    [ -x "$dir/config.sh" ] || fail "the runner isn't unpacked"
    [ -t 0 ] || fail "run it in a terminal: it asks for the registration token"
    echo "  On GitHub: $repo → Settings → Actions → Runners → New self-hosted runner;"
    echo "  copy only the value after --token (valid for one hour)."
    read -r -s -p "  Registration token (hidden): " token; echo
    valid_reg_token "$token" || fail "that isn't a registration token (letters and digits only)"
    ( cd "$dir" && ACTIONS_RUNNER_INPUT_TOKEN="$token" ./config.sh --unattended \
        --url "https://github.com/$repo" --name "$name" --labels "$RUNNER_LABEL" --work _work --replace ) \
        || { unset token; fail "config.sh refused (an expired token? a missing library: see its message)"; }
    unset token
    [ -f "$dir/.runner" ] || fail "config.sh ended without registering"
    ok "registered"
}

step_service() {
    local dir=$1 unit
    say "3. the systemd service (as $(id -un))"
    unit="$(service_unit "$dir" || true)"
    if [ -n "$unit" ] && systemctl is-active --quiet "$unit"; then ok "$unit is running"; return 0; fi
    if [ -n "$unit" ]; then
        todo "$unit is installed but not running: sudo systemctl start $unit"
    elif [ -f "$dir/.runner" ]; then
        todo "run, as dev:"
        printf '        %s\n' "$(service_lines "$dir")"
    else
        todo "after registering"
    fi
}

step_repo() {
    local repo=$1 owner=${1%%/*}
    say "4. what $repo still needs (with your own gh login, on your machine)"
    echo "  - the variable FACTORY_HUMANS, a JSON array of the logins allowed to decide:"
    printf "        gh variable set FACTORY_HUMANS --repo %s --body '[\"%s\"]'\n" "$repo" "$owner"
    echo "  - .github/workflows/factory-commands.yml from ai-factory's templates/product-repo, by PR"
    echo "  - ai-factory checked out on main at ~/src/ai-factory here (or FACTORY_ROOT set on the repo)"
}

check_checkout() {
    local branch
    branch="$(git -C "$ROOT" rev-parse --abbrev-ref HEAD 2>/dev/null || true)"
    [ "$branch" = "main" ] || warn "$ROOT is on '${branch:-?}', not main: the runner runs the CLI from this checkout"
    [ "$ROOT" = "$HOME/src/ai-factory" ] || warn "the workflow looks for ai-factory at ~/src/ai-factory; set FACTORY_ROOT=$ROOT on the repo"
}

main() {
    local product="${1:-}" repo dir
    CHECK=0
    case "${2:-}" in
        --check) CHECK=1 ;;
        "") ;;
        *) sed -n '2,17p' "$0"; exit 2 ;;
    esac
    valid_product "$product" || { sed -n '2,17p' "$0"; exit 2; }
    [ "$(id -u)" -ne 0 ] || fail "run this as dev, not root"
    [ "$(uname -m)" = "x86_64" ] || fail "the pinned runner is for x86_64 only"
    for tool in curl tar sha256sum git; do command -v "$tool" >/dev/null || fail "$tool isn't installed"; done
    repo="$(product_repo "$product")" || fail "products/$product/sandbox.env has no valid REPOS: is the product registered?"
    dir="$(runner_dir "$product")"
    check_checkout
    step_download "$dir"
    step_register "$dir" "$repo" "$(runner_name "$product")"
    step_service "$dir"
    step_repo "$repo"
    say "done"
}

[[ "${BASH_SOURCE[0]}" == "$0" ]] || return 0
main "$@"
