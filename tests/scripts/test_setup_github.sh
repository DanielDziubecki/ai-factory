#!/usr/bin/env bash
# Sourced by run.sh. Tests scripts/setup-github.sh without GitHub or Incus.
# shellcheck disable=SC2329  # t_* run by name through check/refuses

sg() { (
    # shellcheck source=/dev/null
    source "$ROOT/scripts/setup-github.sh"
    "$@"
); }

check "a classic token is recognised" sg valid_classic_token ghp_0123456789abcdefghijABCDEFGHIJ012345
refuses "a fine-grained token is refused (it can't reach a collaborator's repo)" sg valid_classic_token github_pat_11ABCDEFG0123456789_abcdefghijklmnopqrstuvwxyz
refuses "a token with a quote is refused (it goes into curl's config)" sg valid_classic_token 'ghp_0123456789abcdefghijABCDEFGHIJ0123"5'
check "scope public_repo alone is accepted" sg scopes_ok "public_repo"
check "scope repo alone is accepted (private repos later)" sg scopes_ok "repo"
refuses "public_repo plus workflow is refused" sg scopes_ok "public_repo, workflow"
refuses "repo plus workflow is refused (it could change CI)" sg scopes_ok "repo, workflow"
refuses "admin scopes are refused" sg scopes_ok "admin:org, repo"
refuses "no scopes are refused" sg scopes_ok ""
check "public_repo plus project is accepted (the board, ADR-033)" sg scopes_ok "project, public_repo"
check "the order of the scopes doesn't matter" sg scopes_ok "public_repo, project"
check "repo plus project is accepted" sg scopes_ok "repo, project"
refuses "project alone is refused (it can't open a PR)" sg scopes_ok "project"
refuses "project plus workflow is refused" sg scopes_ok "project, public_repo, workflow"
refuses "read:project alone with public_repo is refused (it can't move cards)" sg scopes_ok "public_repo, read:project"

t_header() {
    local h=$'HTTP/2 200\r\nX-OAuth-Scopes: repo\r\ngithub-authentication-token-expiration: 2027-03-06 10:00:00 UTC\r\n'
    [ "$(sg header_value "$h" x-oauth-scopes)" = "repo" ] &&
        [ "$(sg header_value "$h" GitHub-Authentication-Token-Expiration)" = "2027-03-06 10:00:00 UTC" ]
}
check "headers are read case-insensitively, without CR" t_header

t_repos() { sg product_repos | grep -qx 'DanielDziubecki/job-radar'; }
check "the product repos come from products/*/sandbox.env" t_repos
t_names() { sg product_names | grep -qx 'job-radar'; }
check "the sandboxes are the registered products" t_names

t_private() {
    printf 'A=1\n' | sg write_private "$TMP/gh/github.env"
    [ "$(sg file_mode "$TMP/gh/github.env")" = "600" ]
}
check "the token file is written with mode 600" t_private
