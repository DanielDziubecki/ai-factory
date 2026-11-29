#!/usr/bin/env bash
# Regression tests for scripts/vps-setup.sh and scripts/sandbox.sh. Each test calls a function of
# a script that was sourced (sourced, the scripts only define their functions), in a subshell, so
# a `fail` (exit) ends only that test. Needs bash and python3; no root, no Incus, no network.
#   bash tests/scripts/run.sh
set -uo pipefail

ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
TMP="$(mktemp -d)"
trap 'rm -rf "$TMP"' EXIT
passed=0 failed=0

# check <name> <command...>: passes when the command succeeds
check() {
    local name=$1; shift
    if ( "$@" ) >"$TMP/out" 2>&1; then
        passed=$((passed + 1)); printf '  ok    %s\n' "$name"
    else
        failed=$((failed + 1)); printf '  FAIL  %s\n' "$name"; sed 's/^/        /' "$TMP/out"
    fi
}
# refuses <name> <command...>: passes when the command fails (a refusal is the expected result).
# Runs in this shell's subshell, like check, so the test's functions exist; a "command not
# found" counts as a broken test, not as a refusal.
refuses() {
    local name=$1; shift
    if ( "$@" ) >"$TMP/out" 2>&1; then
        failed=$((failed + 1)); printf '  FAIL  %s (it was accepted)\n' "$name"
    elif grep -q 'command not found' "$TMP/out"; then
        failed=$((failed + 1)); printf '  FAIL  %s (broken test)\n' "$name"; sed 's/^/        /' "$TMP/out"
    else
        passed=$((passed + 1)); printf '  ok    %s\n' "$name"
    fi
}

for t in "$ROOT"/tests/scripts/test_*.sh; do
    printf '\n== %s\n' "${t#"$ROOT"/}"
    # shellcheck source=/dev/null
    source "$t"
done

printf '\n%d passed, %d failed\n' "$passed" "$failed"
[ "$failed" -eq 0 ]
