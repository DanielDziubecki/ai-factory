#!/usr/bin/env bash
# Sets up Phase 2 step 2 on the VPS (docs/SETUP.md step 11, ADR-020, ADR-021): push notifications
# through ntfy, the Langfuse Viewer key for `factory diagnose`, and the daily summary in cron.
# Run it on the VPS as the factory's user (dev), from the ai-factory folder; no sudo:
#   bash scripts/setup-notify.sh                 # does whatever isn't done yet; safe to run again
#   bash scripts/setup-notify.sh --check         # only shows what is done
#   bash scripts/setup-notify.sh --time 19:07    # the summary's time of day (server time)
#
# What it does, each step only if not done yet:
#  1. ~/.config/factory/ntfy.env with a random topic (mode 600), shows the name once so you can
#     subscribe in the ntfy app, then sends a test push
#  2. ~/.config/factory/langfuse-viewer.env: asks for the Viewer key (the secret isn't echoed),
#     checks that it reads from Langfuse and isn't the Application key from langfuse.env
#  3. a cron line for `factory summary --notify` once a day
#  4. sends a real summary through the factory itself, end to end
# Keys are typed into this script on the VPS only; never paste them into a chat or a repo.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CONFIG_DIR="${FACTORY_CONFIG_DIR:-$HOME/.config/factory}"
NTFY_SERVER_DEFAULT="https://ntfy.sh"
LANGFUSE_HOST_DEFAULT="https://cloud.langfuse.com"
CRON_MARK="factory summary --notify"

say() { printf '\n== %s\n' "$*"; }
ok() { printf '  ok    %s\n' "$*"; }
todo() { printf '  todo  %s\n' "$*"; }
warn() { printf '  WARN  %s\n' "$*" >&2; }
fail() { echo "  FAIL  $*" >&2; exit 1; }

# ---------- pure helpers (tested in tests/scripts/test_setup_notify.sh) ----------

valid_topic() { [[ "$1" =~ ^[A-Za-z0-9_-]{20,64}$ ]]; }
valid_public_key() { [[ "$1" =~ ^pk-lf-[A-Za-z0-9-]{8,}$ ]]; }
valid_secret_key() { [[ "$1" =~ ^sk-lf-[A-Za-z0-9-]{8,}$ ]]; }
valid_host() { [[ "$1" =~ ^https://[A-Za-z0-9.-]+(:[0-9]+)?$ ]]; }
valid_time() { [[ "$1" =~ ^([01][0-9]|2[0-3]):[0-5][0-9]$ ]]; }

# A topic nobody can guess: "factory-" and 24 random hex characters.
make_topic() { printf 'factory-%s\n' "$(od -An -N12 -tx1 /dev/urandom | tr -d ' \n')"; }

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

# The cron line for the daily summary at HH:MM.
cron_line() {
    local hh=${1%%:*} mm=${1##*:}
    printf '%d %d * * * cd %s && bash -lc '\''dotnet run --project src/Factory.Cli -- summary --notify'\'' >> %s/.local/state/factory/summary.log 2>&1 # %s\n' \
        "$((10#$mm))" "$((10#$hh))" "$ROOT" "$HOME" "$CRON_MARK"
}

has_cron() { crontab -l 2>/dev/null | grep -qF "# $CRON_MARK"; }

add_cron() {
    local line=$1 current
    current="$(crontab -l 2>/dev/null || true)"   # read it fully before writing
    printf '%s%s\n' "${current:+$current$'\n'}" "$line" | crontab -
}

# curl with a basic-auth user from stdin, so the secret never shows in `ps`.
# Args: user (pk:sk) url. Prints the HTTP status.
http_status_with_auth() {
    local user=$1 url=$2
    printf 'user = "%s"\n' "$user" | curl -s -o /dev/null -w '%{http_code}' --max-time 20 -K - "$url" || echo 000
}

# ---------- steps ----------

step_ntfy() {
    local file="$CONFIG_DIR/ntfy.env" topic server status
    say "1. push notifications (ntfy)"
    if [ -f "$file" ]; then
        ensure_private "$file"
        topic="$(env_value "$file" NTFY_TOPIC)"
        valid_topic "$topic" || fail "$file has no NTFY_TOPIC of 20+ letters, digits, - or _ (delete the file and run again)"
        ok "ntfy.env exists"
        [ "$CHECK" -eq 0 ] || return 0
    else
        [ "$CHECK" -eq 0 ] || { todo "no $file"; return 0; }
        topic="$(make_topic)"
        printf 'NTFY_TOPIC=%s\n' "$topic" | write_private "$file"
        ok "created $file with a random topic"
        cat <<EOF

  In the ntfy app on your phone: +  →  topic name below, server ntfy.sh  →  Subscribe.

      $topic

  This name is the only thing that keeps the topic private: don't share it.
EOF
        read -r -p "  Subscribed? Press Enter to send a test push... " _
    fi
    server="$(env_value "$file" NTFY_SERVER)"; server="${server:-$NTFY_SERVER_DEFAULT}"
    status="$(curl -s -o /dev/null -w '%{http_code}' --max-time 20 -H "Title: factory: test" \
        -d "If you see this, the factory can reach your phone." "$server/$topic" || echo 000)"
    [ "$status" = "200" ] || fail "ntfy answered HTTP $status (network or allowlist?)"
    ok "test push sent; it should be on your phone now"
}

step_viewer() {
    local file="$CONFIG_DIR/langfuse-viewer.env" app="$CONFIG_DIR/langfuse.env" host pk sk status
    say "2. Langfuse Viewer key (factory diagnose)"
    if [ -f "$file" ]; then
        ensure_private "$file"
        ok "langfuse-viewer.env exists"
    else
        [ "$CHECK" -eq 0 ] || { todo "no $file"; return 0; }
        cat <<'EOF'
  In Langfuse (project ai-factory): Settings → API Keys → Create new API key,
  permission "Viewer", expiry 1 year. Type its values here (the secret isn't shown).
EOF
        # the same project and region as the Application key; asking for it invited pasting a key here
        host="$(env_value "$app" LANGFUSE_HOST)"; host="${host:-$LANGFUSE_HOST_DEFAULT}"
        valid_host "$host" || fail "LANGFUSE_HOST in langfuse.env isn't an https host"
        printf '  Langfuse: %s (from langfuse.env)\n' "$host"
        read -r -p "  Public key (pk-lf-...): " pk
        valid_public_key "$pk" || fail "that doesn't look like a Langfuse public key"
        [ "$pk" != "$(env_value "$app" LANGFUSE_PUBLIC_KEY)" ] || fail "that's the Application key from langfuse.env; create a separate Viewer key"
        read -r -s -p "  Secret key (sk-lf-..., hidden): " sk; echo
        valid_secret_key "$sk" || fail "that doesn't look like a Langfuse secret key"
        printf 'LANGFUSE_HOST=%s\nLANGFUSE_PUBLIC_KEY=%s\nLANGFUSE_SECRET_KEY=%s\n' "$host" "$pk" "$sk" | write_private "$file"
        unset sk
        ok "created $file"
    fi
    host="$(env_value "$file" LANGFUSE_HOST)"; host="${host:-$LANGFUSE_HOST_DEFAULT}"
    status="$(http_status_with_auth "$(env_value "$file" LANGFUSE_PUBLIC_KEY):$(env_value "$file" LANGFUSE_SECRET_KEY)" \
        "$host/api/public/v2/observations?limit=1&fields=core")"
    case "$status" in
        200) ok "the key reads observations from $host" ;;
        401|403) fail "Langfuse refused the key (HTTP $status): wrong values or region? Delete $file and run again" ;;
        *) fail "Langfuse answered HTTP $status" ;;
    esac
}

step_cron() {
    say "3. daily summary (cron, $TIME server time)"
    command -v crontab >/dev/null || fail "crontab isn't installed"
    if has_cron; then ok "cron line exists"; return 0; fi
    [ "$CHECK" -eq 0 ] || { todo "no cron line"; return 0; }
    mkdir -p "$HOME/.local/state/factory"
    add_cron "$(cron_line "$TIME")"
    has_cron || fail "the cron line didn't stick"
    ok "added: $(cron_line "$TIME")"
}

step_end_to_end() {
    say "4. a real summary through the factory"
    [ "$CHECK" -eq 0 ] || { printf '  skip  with --check (it would send a push)\n'; return 0; }
    command -v dotnet >/dev/null || { warn "dotnet isn't on PATH here; skipping (cron uses a login shell)"; return 0; }
    (cd "$ROOT" && dotnet run --project src/Factory.Cli -- summary --notify) || fail "factory summary --notify failed"
    ok "summary sent; check your phone"
}

main() {
    CHECK=0 TIME="19:07"
    while [ $# -gt 0 ]; do
        case "$1" in
            --check) CHECK=1 ;;
            --time) TIME="${2:-}"; shift ;;
            *) sed -n '2,16p' "$0"; exit 2 ;;
        esac
        shift
    done
    valid_time "$TIME" || fail "--time is HH:MM, 24h: $TIME"
    [ "$(id -u)" -ne 0 ] || fail "run this as the factory's user (dev), not root"
    command -v curl >/dev/null || fail "curl isn't installed"
    if [ "$CHECK" -eq 0 ] && [ ! -t 0 ]; then fail "run it in a terminal: it asks for keys"; fi
    step_ntfy
    step_viewer
    step_cron
    step_end_to_end
    say "done"
}

# Sourced (by the tests), the script only defines its functions.
[[ "${BASH_SOURCE[0]}" == "$0" ]] || return 0
main "$@"
