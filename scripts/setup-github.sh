#!/usr/bin/env bash
# Gives the factory its GitHub identity (ADR-022): the agent account's token, held only by the
# executor on the VPS, and no GitHub login in any sandbox. Run it on the VPS as dev, from the
# ai-factory folder; no sudo (dev is in incus-admin):
#   bash scripts/setup-github.sh            # does whatever isn't done yet; safe to run again
#   bash scripts/setup-github.sh --check    # only shows what is done
#
# What it does:
#  1. ~/.config/factory/github.env (mode 600): asks for the agent account's classic token (not
#     shown) and checks it: scope `public_repo` (or `repo`), and `project` for the board (ADR-033), nothing else, not your own account, write but not admin on every
#     registered product repo; shows when it expires
#  2. every product's sandbox (products/*/sandbox.env): logs the agent out of GitHub and removes
#     git's credential helper, so nothing in a sandbox can act on GitHub
# Create the token as the agent account (ddagents-ai): Settings → Developer settings → Personal
# access tokens → Tokens (classic), scopes `public_repo` (under `repo`) and `project`, 90 days. Type it here only.
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
CONFIG_DIR="${FACTORY_CONFIG_DIR:-$HOME/.config/factory}"
AGENT="agent"

say() { printf '\n== %s\n' "$*"; }
ok() { printf '  ok    %s\n' "$*"; }
todo() { printf '  todo  %s\n' "$*"; }
warn() { printf '  WARN  %s\n' "$*" >&2; }
fail() { echo "  FAIL  $*" >&2; exit 1; }

# ---------- pure helpers (tested in tests/scripts/test_setup_github.sh) ----------

valid_classic_token() { [[ "$1" =~ ^ghp_[A-Za-z0-9]{36,}$ ]]; }
valid_login() { [[ "$1" =~ ^[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?$ ]]; }

# Scopes from GitHub's X-OAuth-Scopes header are fine when they are exactly "public_repo"
# (preferred: public repos only, so no private repo is reachable even by mistake) or "repo"
# (for private product repos later): no workflow (it could change CI), no admin, no delete_repo.
# Plus "project" for the board (ADR-033): it reaches only projects the account owns or is added to.
# GitHub lists scopes in any order, so they are sorted before the check.
scopes_ok() {
    local sorted
    sorted="$(tr -d ' \r' <<<"$1" | tr ',' '\n' | sed '/^$/d' | sort | paste -sd, -)"
    case "$sorted" in public_repo|repo|project,public_repo|project,repo) return 0 ;; *) return 1 ;; esac
}

# A header's value from `curl -D` output (case-insensitive name).
header_value() { tr -d '\r' <<<"$1" | awk -v n="$(tr '[:upper:]' '[:lower:]' <<<"$2")" -F': ' 'tolower($1) == n {print $2; exit}'; }

# The repos of every registered product, one owner/name per line.
product_repos() {
    local f
    for f in "$ROOT"/products/*/sandbox.env; do
        [ -f "$f" ] || continue
        ( REPOS=(); # shellcheck source=/dev/null
          . "$f"; printf '%s\n' "${REPOS[@]}" )
    done | sort -u
}

product_names() {
    local f
    for f in "$ROOT"/products/*/sandbox.env; do [ -f "$f" ] && basename "$(dirname "$f")"; done
}

file_mode() { stat -c '%a' "$1" 2>/dev/null || stat -f '%Lp' "$1"; }

env_value() { [ -f "$1" ] || return 0; sed -n "s/^$2=//p" "$1" | tail -n1; }

write_private() {
    mkdir -p "$(dirname "$1")"
    ( umask 077; cat > "$1" )
    chmod 600 "$1"
}

# `gh api` with the token in its environment only (not in `ps`), and the factory's own gh
# config dir, like the executor (src/Factory.Core/GitHub/Gh.cs). Args: token, then gh's args.
gh_as() {
    local token=$1; shift
    mkdir -p "$HOME/.local/state/factory/gh"
    GH_TOKEN="$token" GH_CONFIG_DIR="$HOME/.local/state/factory/gh" GH_PROMPT_DISABLED=1 GH_HOST=github.com gh "$@"
}

# ---------- steps ----------

check_token() {
    local token=$1 head login scopes expiry repo owner perms
    head="$(gh_as "$token" api -i /user 2>/dev/null)" || fail "GitHub refused the token (wrong or expired?)"
    login="$(gh_as "$token" api /user --jq .login)"
    scopes="$(header_value "$head" x-oauth-scopes)"
    expiry="$(header_value "$head" github-authentication-token-expiration)"
    [ -n "$login" ] || fail "GitHub didn't say whose token this is"
    scopes_ok "$scopes" || fail "the token's scopes are '${scopes:-none}'; make a classic token with 'public_repo', and 'project' for the board"
    while read -r repo; do
        [ -n "$repo" ] || continue
        owner="${repo%%/*}"
        [ "$login" != "$owner" ] || fail "the token is $owner's own, the owner of $repo: use the agent account's"
        perms="$(gh_as "$token" api "repos/$repo" --jq '"\(.permissions.push) \(.permissions.admin)"' 2>/dev/null)" \
            || fail "$login can't see $repo"
        [ "${perms%% *}" = "true" ] || fail "$login can't write to $repo: invite it as a collaborator (write) and accept"
        [ "${perms##* }" = "false" ] || fail "$login is admin on $repo: give it write only"
        ok "$login: write, not admin, on $repo"
    done < <(product_repos)
    ok "token of $login, scope $(tr -d ' \r' <<<"$scopes")${expiry:+, expires $expiry}"
    LOGIN="$login"
}

step_token() {
    local file="$CONFIG_DIR/github.env" token
    say "1. the factory's GitHub token (executor only)"
    if [ -f "$file" ]; then
        [ "$(file_mode "$file")" = "600" ] || { chmod 600 "$file"; warn "$file is now 600"; }
        check_token "$(env_value "$file" GITHUB_TOKEN)"
        [ "$(env_value "$file" GITHUB_LOGIN)" = "$LOGIN" ] || fail "GITHUB_LOGIN in $file isn't the token's account; delete the file and run again"
        return 0
    fi
    [ "$CHECK" -eq 0 ] || { todo "no $file"; return 0; }
    [ -t 0 ] || fail "run it in a terminal: it asks for the token"
    read -r -s -p "  The agent account's classic token (ghp_..., hidden): " token; echo
    valid_classic_token "$token" || fail "that isn't a classic token (ghp_...)"
    check_token "$token"
    valid_login "$LOGIN" || fail "unexpected login"
    printf 'GITHUB_LOGIN=%s\nGITHUB_TOKEN=%s\n' "$LOGIN" "$token" | write_private "$file"
    unset token
    ok "created $file"
}

# runs a command as the agent inside sandbox $1
as_agent() { local name=$1; shift; incus exec "$name" -- su -l "$AGENT" -c "$*"; }

step_sandboxes() {
    local name
    say "2. no GitHub login in any sandbox"
    command -v incus >/dev/null || { warn "incus isn't here; skipping"; return 0; }
    while read -r name; do
        [ -n "$name" ] || continue
        if ! incus info "$name" >/dev/null 2>&1; then todo "$name: no sandbox yet"; continue; fi
        if as_agent "$name" 'gh auth status --hostname github.com' >/dev/null 2>&1 \
            || as_agent "$name" 'git config --global --get-regexp "^credential\."' >/dev/null 2>&1; then
            [ "$CHECK" -eq 0 ] || { todo "$name: the agent still has a GitHub login"; continue; }
            as_agent "$name" 'gh auth logout --hostname github.com' >/dev/null 2>&1 || true
            as_agent "$name" 'git config --global --remove-section credential.https://github.com 2>/dev/null; git config --global --remove-section credential.https://gist.github.com 2>/dev/null; true'
            ! as_agent "$name" 'gh auth status --hostname github.com' >/dev/null 2>&1 || fail "$name: the GitHub login is still there"
            ok "$name: logged out of GitHub"
        else
            ok "$name: no GitHub login"
        fi
    done < <(product_names)
}

main() {
    CHECK=0
    case "${1:-}" in
        --check) CHECK=1 ;;
        "") ;;
        *) sed -n '2,15p' "$0"; exit 2 ;;
    esac
    [ "$(id -u)" -ne 0 ] || fail "run this as dev, not root"
    command -v gh >/dev/null || fail "gh isn't installed (vps-setup.sh base installs it)"
    step_token
    step_sandboxes
    say "done"
}

[[ "${BASH_SOURCE[0]}" == "$0" ]] || return 0
main "$@"
