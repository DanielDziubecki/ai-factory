#!/usr/bin/env bash
# Sourced by run.sh. Tests scripts/setup-jev.sh without network or a real key.
# shellcheck disable=SC2329  # t_* run by name through check/refuses

sj() { (
    # shellcheck source=/dev/null
    source "$ROOT/scripts/setup-jev.sh"
    "$@"
); }

FAKE_KEY="sk-or-v1-$(printf '0123456789abcdef%.0s' 1 2 3 4)"
check "an OpenRouter key is recognised" sj valid_key "$FAKE_KEY"
refuses "a Langfuse key is not an OpenRouter key" sj valid_key sk-lf-1234abcd-ef56
refuses "a short key is refused" sj valid_key sk-or-v1-abc
refuses "a key with a quote is refused (it goes into a KEY=value file)" sj valid_key "${FAKE_KEY}\""
refuses "a key with a newline is refused" sj valid_key "${FAKE_KEY}"$'\n'"X=1"

t_jev_private() {
    local f="$TMP/jev/openrouter.env"
    printf 'OPENROUTER_API_KEY=%s\n' "$FAKE_KEY" | sj write_private "$f"
    [ "$(sj file_mode "$f")" = "600" ] && [ "$(sj env_value "$f" OPENROUTER_API_KEY)" = "$FAKE_KEY" ]
}
check "the key file is written with mode 600 and read back" t_jev_private

t_jev_check_writes_nothing() {
    local d="$TMP/jev-check"
    FACTORY_CONFIG_DIR="$d" bash "$ROOT/scripts/setup-jev.sh" --check >/dev/null 2>&1 </dev/null
    [ ! -e "$d/openrouter.env" ]
}
check "--check writes no key file" t_jev_check_writes_nothing
