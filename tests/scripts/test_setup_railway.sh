#!/usr/bin/env bash
# Sourced by run.sh. Tests scripts/setup-railway.sh without network or a real token.
# shellcheck disable=SC2329  # t_* run by name through check/refuses

sr() { (
    # shellcheck source=/dev/null
    source "$ROOT/scripts/setup-railway.sh"
    "$@"
); }

# made at run time, so no token-shaped literal is in the repo
FAKE_TOKEN="$(printf '%08d-%04d-%04d-%04d-%012d' 1 2 3 4 5)"

check "a Railway project token is recognised" sr valid_token "$FAKE_TOKEN"
refuses "a short token is refused" sr valid_token abc-123
refuses "a token with a quote is refused (it goes into a KEY=value file)" sr valid_token "${FAKE_TOKEN}\""
refuses "a token with a newline is refused" sr valid_token "${FAKE_TOKEN}"$'\n'"X=1"
refuses "a token with a space is refused" sr valid_token "${FAKE_TOKEN} x"
check "a product name is accepted" sr valid_product job-radar
refuses "a product name with a slash is refused" sr valid_product ../etc

t_token_key() { [ "$(sr token_key job-radar staging)" = "RAILWAY_TOKEN_JOB_RADAR_STAGING" ]; }
check "the key names the product and the environment as the factory reads it" t_token_key

t_environments() {
    local f="$TMP/railway-deploy.yml"
    printf 'environments:\n  staging:\n    railway_environment: production\n' > "$f"
    [ "$(sr deploy_environments "$f")" = "staging" ] || return 1
    printf '  production:\n    railway_environment: live\n' >> "$f"
    [ "$(sr deploy_environments "$f" | tr '\n' ' ')" = "staging production " ]
}
check "a product without a production block is asked for one token" t_environments

t_append_private() {
    local f="$TMP/railway/railway.env"
    printf 'RAILWAY_TOKEN_A_STAGING=%s\n' "$FAKE_TOKEN" | sr append_private "$f"
    printf 'RAILWAY_TOKEN_A_PRODUCTION=%s\n' "x$FAKE_TOKEN" | sr append_private "$f"
    [ "$(sr file_mode "$f")" = "600" ] \
        && [ "$(sr env_value "$f" RAILWAY_TOKEN_A_STAGING)" = "$FAKE_TOKEN" ] \
        && [ "$(sr env_value "$f" RAILWAY_TOKEN_A_PRODUCTION)" = "x$FAKE_TOKEN" ]
}
check "tokens are appended to a mode 600 file and read back" t_append_private

t_check_writes_nothing() {
    local d="$TMP/railway-check"
    FACTORY_CONFIG_DIR="$d" bash "$ROOT/scripts/setup-railway.sh" job-radar --check >/dev/null 2>&1 </dev/null
    [ ! -e "$d/railway.env" ]
}
check "--check writes no token file" t_check_writes_nothing

t_no_product() { bash "$ROOT/scripts/setup-railway.sh" --check >/dev/null 2>&1 </dev/null; }
refuses "it needs a product" t_no_product

t_unknown_product() { bash "$ROOT/scripts/setup-railway.sh" no-such-product --check >/dev/null 2>&1 </dev/null; }
refuses "a product without deploy.yml is refused" t_unknown_product

t_clean_paste() { [ "$(sr clean_token $'\e[200~'"  $FAKE_TOKEN"$'\r '$'\e[201~')" = "$FAKE_TOKEN" ]; }
check "a pasted token loses the terminal's paste markers, CR and spaces" t_clean_paste
t_clean_keeps_inner() { ! sr valid_token "$(sr clean_token "${FAKE_TOKEN} x")"; }
check "cleaning keeps a space inside the token, so it is still refused" t_clean_keeps_inner
t_problem_hides_token() {
    local p; p="$(sr token_problem "${FAKE_TOKEN}.x")"
    [[ "$p" == *"38 characters"* && "$p" == *"symbols other than '-' and '_': ."* && "$p" != *"$FAKE_TOKEN"* && "$p" != *0000* ]]
}
check "the reason names the length and the stray symbol, never the token" t_problem_hides_token
t_problem_short() { [[ "$(sr token_problem abc)" == "3 characters (a token has 20 to 100)" ]]; }
check "a short value is described by its length" t_problem_short

# Railway's current tokens: rlwy_proj_ and a body with '_' and '-' (built here, no literal)
NEW_TOKEN="$(printf 'rl%s_proj_%s_%s' wy "$(printf '%016d' 7)" "$(printf '%012d' 9)")"
check "a token in Railway's rlwy_proj_ format is recognised" sr valid_token "$NEW_TOKEN"
t_clean_new() { [ "$(sr clean_token $'\e[200~'"$NEW_TOKEN"$'\r\e[201~')" = "$NEW_TOKEN" ]; }
check "a pasted rlwy_proj_ token survives the cleaning" t_clean_new
