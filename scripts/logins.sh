#!/usr/bin/env bash
# The logins the factory needs, one after another, for you to complete: as dev on the VPS, and as
# agent inside each sandbox (there it is /opt/factory/scripts/logins.sh):
#   bash scripts/logins.sh
# A login that already works is skipped, so running it again is safe. Each one is the tool's own
# login command; this script never reads or prints a credential. There is no GitHub login: the
# executor acts on GitHub with its own token (scripts/setup-github.sh, ADR-022).
set -uo pipefail
export PATH="$HOME/.local/bin:$PATH"

failed=0

# login <name> <command that succeeds when logged in> <login command...>
login() {
    local name=$1 check=$2
    shift 2
    if bash -c "$check" >/dev/null 2>&1; then
        printf '  done     %s\n' "$name"
        return
    fi
    printf '\n== %s: %s\n' "$name" "$*"
    if "$@" && bash -c "$check" >/dev/null 2>&1; then
        printf '  done     %s\n' "$name"
    else
        printf '  failed   %s: run this script again\n' "$name"
        failed=1
    fi
}

login "Claude Code" "claude auth status --text" claude auth login
# No GitHub login here: the repos are public (ADR-014) and only the executor acts on GitHub,
# with the token from scripts/setup-github.sh (ADR-022). A sandbox must not hold one.
if ! id -nG 2>/dev/null | grep -qw sudo && gh auth status >/dev/null 2>&1; then
    printf '  WARN     a GitHub login is present; the factory removes it: on the VPS, bash scripts/setup-github.sh\n'
    failed=1
else
    printf '  skip     GitHub: no login needed (ADR-022)\n'
fi
login "ChatGPT in Pi" "pi auth check --provider openai-codex" pi auth login openai-codex --no-browser
# Optional (ADR-100): the Qwen Token Plan key, the judges' fallback when ChatGPT hits its limit. `bash logins.sh qwen`
# asks for it: paste the plan's own key (sk-sp-...) into Pi's hidden prompt; without it the fallback is skipped.
if [ "${1:-}" = qwen ]; then
    login "Qwen Token Plan in Pi" "pi auth check --provider qwen-token-plan-individual" pi auth login qwen-token-plan-individual --api-key
elif pi auth check --provider qwen-token-plan-individual >/dev/null 2>&1; then
    printf '  done     Qwen Token Plan in Pi\n'
else
    printf '  skip     Qwen Token Plan: optional, bash logins.sh qwen once you have the plan (ADR-100)\n'
fi

# dev needs a password for sudo; agent in a sandbox has no sudo, so no password
if id -nG 2>/dev/null | grep -qw sudo; then
    passwd -S "$USER" 2>/dev/null | grep -q " P " \
        || printf '  todo     a password for %s: as root, passwd %s (sudo needs it)\n' "$USER" "$USER"
fi

exit "$failed"
