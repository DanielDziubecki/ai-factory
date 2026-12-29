#!/usr/bin/env bash
# Gives the factory's deploy step (ADR-062) its Railway access: one project token per environment
# of a product, held only by the executor on the VPS. Run it on the VPS as dev, from the ai-factory
# folder; no sudo:
#   bash scripts/setup-railway.sh PRODUCT            # does whatever isn't done yet; safe to run again
#   bash scripts/setup-railway.sh PRODUCT --check    # only shows what is done
#
# What it does:
#  1. ~/.config/factory/railway.env (mode 600): asks for the project token of each environment in
#     products/PRODUCT/deploy.yml (not shown; production is optional) and adds RAILWAY_TOKEN_<PRODUCT>_STAGING / _PRODUCTION
#  2. `factory deploy --product PRODUCT --check`: each token reaches its own Railway environment
#     (the names in products/PRODUCT/deploy.yml), every service there exists, and Railway's API has
#     every operation the deploy step uses. Changes nothing in Railway.
# Make the tokens in Railway: the project → Settings → Tokens → one token for the staging
# environment, one for production (docs/SETUP.md, "Railway"). Type them here only; never into a
# chat, a file in a repo, or a sandbox.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CONFIG_DIR="${FACTORY_CONFIG_DIR:-$HOME/.config/factory}"

say() { printf '\n== %s\n' "$*"; }
ok() { printf '  ok    %s\n' "$*"; }
todo() { printf '  todo  %s\n' "$*"; }
warn() { printf '  WARN  %s\n' "$*" >&2; }
fail() { echo "  FAIL  $*" >&2; exit 1; }

# ---------- pure helpers (tested in tests/scripts/test_setup_railway.sh) ----------

# A product's name as products/ has it (the same rule as the factory's ProductRegistration).
valid_product() { [[ "$1" =~ ^[a-z][a-z0-9-]{1,30}$ ]]; }

# A Railway project token: letters, digits, '-' and '_' only (rlwy_proj_…; it is written into a KEY=value file).
valid_token() { [[ "$1" =~ ^[A-Za-z0-9_-]{20,100}$ ]]; }

# A pasted token without what a terminal adds around it: a carriage return, the bracketed-paste
# markers (ESC[200~ … ESC[201~) and surrounding spaces. Whatever else is wrong stays wrong.
clean_token() {
    local t="$1"
    t="${t//$'\r'/}"
    t="${t//$'\e[200~'/}"
    t="${t//$'\e[201~'/}"
    t="${t#"${t%%[![:space:]]*}"}"
    t="${t%"${t##*[![:space:]]}"}"
    printf '%s' "$t"
}

# Why a value isn't a token, without showing it: its length and the kinds of characters that don't
# belong. Symbols are named (one each); letters and digits never are.
token_problem() {
    local t="$1" why="${#1} characters" symbols
    [ "${#t}" -ge 20 ] && [ "${#t}" -le 100 ] || why="$why (a token has 20 to 100)"
    [[ "$t" =~ [[:space:]] ]] && why="$why; has whitespace inside"
    [[ "$t" =~ [[:cntrl:]] ]] && why="$why; has control characters (a terminal escape?)"
    symbols="$(LC_ALL=C tr -d 'A-Za-z0-9_-' <<<"$t" | LC_ALL=C tr -d '[:space:][:cntrl:]' | fold -w1 | sort -u | tr -d '\n')"
    [ -z "$symbols" ] || why="$why; has symbols other than '-' and '_': $symbols"
    printf '%s' "$why"
}

# The key of a product's token for one environment: RAILWAY_TOKEN_JOB_RADAR_STAGING.
token_key() {
    local product env
    product="$(tr '[:lower:]' '[:upper:]' <<<"$1" | tr '-' '_')"
    env="$(tr '[:lower:]' '[:upper:]' <<<"$2")"
    printf 'RAILWAY_TOKEN_%s_%s\n' "$product" "$env"
}

# The environments a deploy.yml has: staging always, production when it has that block (ADR-092).
deploy_environments() {
    echo staging
    ! grep -qE '^[[:space:]]+production:[[:space:]]*(#.*)?$' "$1" || echo production
}

# The value of KEY in an env file, or nothing.
env_value() {
    local file=$1 key=$2
    [ -f "$file" ] || return 0
    sed -n "s/^$key=//p" "$file" | tail -n1
}

file_mode() { stat -c '%a' "$1" 2>/dev/null || stat -f '%Lp' "$1"; }

# Appends stdin to a file only its owner can read, creating it so (never readable for a moment).
append_private() {
    local file=$1
    mkdir -p "$(dirname "$file")"
    ( umask 077; cat >> "$file" )
    chmod 600 "$file"
}

# ---------- steps ----------

step_tokens() {
    local file="$CONFIG_DIR/railway.env" env key token other=""
    say "1. $PRODUCT's Railway project tokens (railway.env, executor only)"
    if [ -f "$file" ] && [ "$(file_mode "$file")" != "600" ]; then
        chmod 600 "$file"
        warn "$file is now 600"
    fi
    for env in $(deploy_environments "$ROOT/products/$PRODUCT/deploy.yml"); do
        key="$(token_key "$PRODUCT" "$env")"
        token="$(env_value "$file" "$key")"
        if [ -n "$token" ]; then
            valid_token "$token" || fail "$key in $file isn't a Railway token; remove that line and run again"
            [ "$token" != "$other" ] || fail "staging and production have the same token; each environment needs its own"
            other="$token"
            ok "$key is set"
            continue
        fi
        [ "$CHECK" -eq 0 ] || { todo "no $key in $file"; continue; }
        [ -t 0 ] || fail "run it in a terminal: it asks for the tokens"
        read -r -s -p "  Railway project token for $PRODUCT's $env environment (hidden): " token; echo
        token="$(clean_token "$token")"
        valid_token "$token" || fail "that isn't a Railway project token ($(token_problem "$token")); nothing was written"
        [ "$token" != "$other" ] || fail "that is the other environment's token; make one for $env"
        printf '%s=%s\n' "$key" "$token" | append_private "$file"
        other="$token"
        unset token
        ok "added $key to $file (mode 600)"
    done
}

step_check() {
    say "2. the tokens reach their environments (factory deploy --check)"
    if [ "$CHECK" -eq 1 ] && [ ! -f "$CONFIG_DIR/railway.env" ]; then
        todo "no tokens yet"
        return 0
    fi
    (cd "$ROOT" && dotnet run --project src/Factory.Cli -- deploy --product "$PRODUCT" --check --root "$ROOT") \
        || fail "the check failed; its lines above say which environment or service"
    ok "Railway answers as deploy.yml expects"
}

main() {
    CHECK=0
    PRODUCT=""
    while [ $# -gt 0 ]; do
        case "$1" in
            --check) CHECK=1 ;;
            -*) sed -n '2,16p' "$0"; exit 2 ;;
            *) PRODUCT=$1 ;;
        esac
        shift
    done
    valid_product "$PRODUCT" || { sed -n '2,16p' "$0"; exit 2; }
    [ -f "$ROOT/products/$PRODUCT/deploy.yml" ] || fail "no products/$PRODUCT/deploy.yml: the factory doesn't deploy $PRODUCT"
    [ "$(id -u)" -ne 0 ] || fail "run this as dev, not root"
    step_tokens
    step_check
    say "done"
}

# Sourced (by the tests), the script only defines its functions.
[[ "${BASH_SOURCE[0]}" == "$0" ]] || return 0
main "$@"
