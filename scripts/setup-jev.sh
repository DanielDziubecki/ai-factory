#!/usr/bin/env bash
# Sets up the injection gate on the VPS (docs/SETUP.md, ADR-024): the OpenRouter key Jev is
# asked with, before any issue stage runs. Run it on the VPS as the factory's user (dev), from
# the ai-factory folder; no sudo:
#   bash scripts/setup-jev.sh            # does whatever isn't done yet; safe to run again
#   bash scripts/setup-jev.sh --check    # only shows what is done
#
# What it does, each step only if not done yet:
#  1. ~/.config/factory/openrouter.env (mode 600): asks for the key (not echoed)
#  2. runs the gate's answer key once (`factory jev-eval --k 1`): the key, the pinned model and
#     the API's answer shape work, and the questions answer as expected
# Make the key on openrouter.ai → Keys, with a credit limit (a few dollars is years of gate
# calls). Type it into this script on the VPS only; never paste it into a chat or a repo.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CONFIG_DIR="${FACTORY_CONFIG_DIR:-$HOME/.config/factory}"

say() { printf '\n== %s\n' "$*"; }
ok() { printf '  ok    %s\n' "$*"; }
todo() { printf '  todo  %s\n' "$*"; }
warn() { printf '  WARN  %s\n' "$*" >&2; }
fail() { echo "  FAIL  $*" >&2; exit 1; }

# ---------- pure helpers (tested in tests/scripts/test_setup_jev.sh) ----------

# An OpenRouter key: sk-or-v1- and letters or digits only (it is written into a KEY=value file).
valid_key() { [[ "$1" =~ ^sk-or-v1-[A-Za-z0-9]{32,128}$ ]]; }

# The value of KEY in an env file (KEY=value lines, optional quotes), or nothing.
env_value() {
    local file=$1 key=$2
    [ -f "$file" ] || return 0
    sed -n "s/^$key=//p" "$file" | tail -n1 | sed 's/^"\(.*\)"$/\1/'
}

# Mode of a file as three octal digits (GNU and BSD stat).
file_mode() { stat -c '%a' "$1" 2>/dev/null || stat -f '%Lp' "$1"; }

# Writes stdin to a new file that only its owner can read (never readable for a moment).
write_private() {
    local file=$1
    mkdir -p "$(dirname "$file")"
    ( umask 077; cat > "$file" )
    chmod 600 "$file"
}

# Makes sure an existing secret file is 600; the factory refuses it otherwise.
ensure_private() {
    local file=$1 mode
    mode="$(file_mode "$file")"
    if [ "$mode" != "600" ]; then
        chmod 600 "$file"
        warn "$file was $mode, now 600"
    fi
}

# ---------- steps ----------

step_key() {
    local file="$CONFIG_DIR/openrouter.env" key
    say "1. the OpenRouter key (openrouter.env)"
    if [ -f "$file" ]; then
        ensure_private "$file"
        valid_key "$(env_value "$file" OPENROUTER_API_KEY)" \
            || fail "$file has no OPENROUTER_API_KEY=sk-or-v1-… (delete the file and run again)"
        ok "openrouter.env exists"
        return 0
    fi
    [ "$CHECK" -eq 0 ] || { todo "no $file"; return 0; }
    read -r -s -p "  OpenRouter key (sk-or-v1-..., hidden): " key; echo
    valid_key "$key" || fail "that isn't an OpenRouter key (sk-or-v1- and letters or digits); nothing was written"
    printf 'OPENROUTER_API_KEY=%s\n' "$key" | write_private "$file"
    ok "wrote $file (mode 600)"
}

step_eval() {
    say "2. the gate's answer key, once (factory jev-eval --k 1)"
    if [ "$CHECK" -eq 1 ]; then
        todo "run without --check to ask Jev (about \$0.0002)"
        return 0
    fi
    [ -f "$CONFIG_DIR/openrouter.env" ] || fail "no key yet"
    (cd "$ROOT" && dotnet run --project src/Factory.Cli -- jev-eval --root "$ROOT" --k 1) \
        || fail "jev-eval failed; its lines above say which case or what Jev answered"
    ok "Jev answers, and every case passed"
}

main() {
    CHECK=0
    while [ $# -gt 0 ]; do
        case "$1" in
            --check) CHECK=1 ;;
            *) sed -n '2,13p' "$0"; exit 2 ;;
        esac
        shift
    done
    [ "$(id -u)" -ne 0 ] || fail "run this as the factory's user (dev), not root"
    if [ "$CHECK" -eq 0 ] && [ ! -t 0 ] && [ ! -f "$CONFIG_DIR/openrouter.env" ]; then
        fail "run it in a terminal: it asks for the key"
    fi
    step_key
    step_eval
    say "done"
}

# Sourced (by the tests), the script only defines its functions.
[[ "${BASH_SOURCE[0]}" == "$0" ]] || return 0
main "$@"
