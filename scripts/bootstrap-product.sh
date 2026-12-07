#!/usr/bin/env bash
# Creates a product's GitHub repos and turns on their protections (ADR-014). The product's plan
# goes into the product repo (docs/PRODUCT_PLAN.md) and lives only there; ai-factory keeps just
# the product's registration, products/<product>/sandbox.env: what the factory allows it.
# Run it on YOUR computer, from the ai-factory folder, logged in with `gh` as the repos' owner
# (it needs admin rights, which agents never have):
#   bash scripts/bootstrap-product.sh <product> --plan <PRODUCT_PLAN.md> [--agent <login>]          # shows what it would do
#   bash scripts/bootstrap-product.sh <product> --plan <PRODUCT_PLAN.md> [--agent <login>] --apply  # does it
# --plan is needed only while the product repo is still empty (its first commit).
#
# What it does, each step only if not done yet (so running it again is safe):
#  1. public repo <owner>/<product>, filled from templates/product-repo + the plan from --plan,
#     only while it is empty (it never overwrites a repo that has commits)
#  2. settings: delete merged branches, secret scanning + push protection, interaction limits
#     (collaborators only), approval for workflows from outside contributors
#  3. ruleset on main: pull request + checks "check" and "secrets", no direct or force push,
#     no deletion, no bypass
#  4. the factory's labels
#  5. private repo <owner>/<product>-evals for answer keys (no collaborators)
#  6. with --agent: invites that account to the public repo only, with write access
# Needs: bash, git, gh (logged in, with `gh auth setup-git` done).
set -euo pipefail

ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
TEMPLATE="$ROOT/templates/product-repo"
RULESET_NAME="main protection"
REQUIRED_CHECKS=(check secrets)
# workflows in the template that aren't ready: factory-risk runs a PR's own workflow on the VPS
# runner (spoofable, and fork code on the server), factory-stage is a Phase 2 skeleton. They come
# back, rebuilt, when the factory builds them. factory-commands is ready: it does nothing until
# the repo has FACTORY_HUMANS and a `factory` runner.
SKIPPED_WORKFLOWS=(factory-risk.yml factory-stage.yml)

APPLY=0
say() { printf '\n== %s\n' "$*"; }
fail() { echo "$*" >&2; exit 1; }

# act <description> <command...>: runs the command with --apply, otherwise only shows it
act() {
    local what=$1; shift
    if [ "$APPLY" -eq 1 ]; then
        printf '  do    %s\n' "$what"
        "$@"
    else
        printf '  would %s\n' "$what"
    fi
}

valid_product() { [[ "$1" =~ ^[a-z][a-z0-9-]{1,30}$ ]]; }
valid_login() { [[ "$1" =~ ^[A-Za-z0-9]([A-Za-z0-9-]*[A-Za-z0-9])?$ ]]; }

# The plan's one-liner (the first paragraph under "## One-liner", joined into one line), as the
# repo description. Windows line endings are dropped.
plan_description() {
    tr -d '\r' < "$1" | awk '/^## One-liner/ {on=1; next} on && /^## / {exit}
        on && NF {printf "%s%s", (n++ ? " " : ""), $0; next} on && n {exit}' | cut -c1-300
}

# The GitHub noreply address of a login, so commits never carry this computer's own git
# identity (a work e-mail, say) into a public repo. Args: numeric id, login.
noreply_email() { echo "$1+$2@users.noreply.github.com"; }

# Fills folder $1 with the repo's first content: the template without the skipped workflows,
# CODEOWNERS pointing at owner $2, the plan $3 as docs/PRODUCT_PLAN.md, and a private/ ignore.
build_initial_tree() {
    local dest=$1 owner=$2 plan=$3 wf
    cp -R "$TEMPLATE/." "$dest/"
    for wf in "${SKIPPED_WORKFLOWS[@]}"; do rm -f "$dest/.github/workflows/$wf"; done
    # only the rules, not the comments that explain them
    sed -i.bak "/^[[:space:]]*#/!s/@OWNER/@$owner/g" "$dest/.github/CODEOWNERS" && rm -f "$dest/.github/CODEOWNERS.bak"
    cp "$plan" "$dest/docs/PRODUCT_PLAN.md"
    printf '\n# private material (profile, CV, notes) never enters this public repo\nprivate/\nprofile.md\n' >> "$dest/.gitignore"
}

# The ruleset for main, as JSON on stdout.
ruleset_json() {
    local checks="" c
    for c in "${REQUIRED_CHECKS[@]}"; do checks+="${checks:+,}{\"context\":\"$c\"}"; done
    cat <<JSON
{
  "name": "$RULESET_NAME",
  "target": "branch",
  "enforcement": "active",
  "bypass_actors": [],
  "conditions": {"ref_name": {"include": ["~DEFAULT_BRANCH"], "exclude": []}},
  "rules": [
    {"type": "deletion"},
    {"type": "non_fast_forward"},
    {"type": "pull_request", "parameters": {
      "required_approving_review_count": 0, "dismiss_stale_reviews_on_push": false,
      "require_code_owner_review": false, "require_last_push_approval": false,
      "required_review_thread_resolution": false}},
    {"type": "required_status_checks", "parameters": {
      "strict_required_status_checks_policy": false,
      "required_status_checks": [$checks]}}
  ]
}
JSON
}

repo_exists() { gh api "repos/$1" --silent >/dev/null 2>&1; }
repo_empty() { [ "$(gh api "repos/$1/branches" --jq 'length' 2>/dev/null || echo 0)" = "0" ]; }

push_initial_content() {
    local repo=$1 owner=$2 plan=$3 email=$4 tmp
    tmp="$(mktemp -d)"
    build_initial_tree "$tmp" "$owner" "$plan"
    git -C "$tmp" init -q -b main
    git -C "$tmp" add -A
    # the owner's GitHub identity, whatever this computer's git config says
    git -C "$tmp" -c user.name="$owner" -c user.email="$email" \
        commit -q -m "Start from the factory's product template and the product plan"
    git -C "$tmp" push -q "https://github.com/$repo.git" main
    rm -rf "$tmp"
}

json_to_api() { local method=$1 path=$2; shift 2; gh api -X "$method" "$path" --input - >/dev/null <<<"$*"; }

main() {
    local product="" agent="" plan=""
    while [ $# -gt 0 ]; do
        case "$1" in
            --apply) APPLY=1 ;;
            --agent) agent="${2:-}"; shift ;;
            --plan) plan="${2:-}"; shift ;;
            -*) fail "unknown option $1" ;;
            *) [ -z "$product" ] || fail "one product at a time"; product="$1" ;;
        esac
        shift
    done
    [ -n "$product" ] || { sed -n '2,23p' "$0"; exit 2; }
    valid_product "$product" || fail "product names are lowercase letters, digits and -: $product"
    [ -z "$agent" ] || valid_login "$agent" || fail "not a GitHub login: $agent"
    local dir="$ROOT/products/$product"
    [ -f "$dir/sandbox.env" ] || fail "missing $dir/sandbox.env: register the product in ai-factory first (products/README.md)"
    if [ -n "$plan" ]; then
        [ -f "$plan" ] || fail "no plan file at $plan"
        grep -q '^## One-liner' "$plan" || fail "$plan has no '## One-liner' section (see templates/product-repo/docs/PRODUCT_PLAN.md)"
    fi
    command -v gh >/dev/null || fail "gh is not installed"
    local owner
    owner="$(gh api user --jq .login)" || fail "gh is not logged in (gh auth login)"
    local owner_id email
    owner_id="$(gh api user --jq .id)" || fail "couldn't read your GitHub user id"
    email="$(noreply_email "$owner_id" "$owner")"
    [ -z "$agent" ] || [ "$agent" != "$owner" ] || fail "--agent must be the agent's account, not yours"
    local repo="$owner/$product" evals="$owner/$product-evals" desc=""
    [ -z "$plan" ] || desc="$(plan_description "$plan")"
    grep -q "$repo" "$dir/sandbox.env" || fail "$dir/sandbox.env doesn't list $repo in REPOS"
    if [ "$APPLY" -eq 1 ]; then say "APPLYING for $repo"; else say "PLAN for $repo (nothing changes; add --apply to do it)"; fi

    say "1. public repo $repo"
    if repo_exists "$repo"; then
        [ "$(gh api "repos/$repo" --jq .visibility)" = "public" ] || fail "$repo exists but isn't public (ADR-014)"
        echo "  ok    exists"
    else
        act "create public repo $repo" gh repo create "$repo" --public --description "$desc"
    fi
    if ! repo_exists "$repo" || repo_empty "$repo"; then
        [ -n "$plan" ] || fail "$repo is new or empty: give its plan with --plan <file>; it becomes docs/PRODUCT_PLAN.md there"
        act "push the template and the plan as the first commit, as $owner <$email>" push_initial_content "$repo" "$owner" "$plan" "$email"
    else
        echo "  ok    has commits; not touching its content"
    fi

    say "2. settings"
    act "delete branches after merge" json_to_api PATCH "repos/$repo" '{"delete_branch_on_merge": true}'
    act "turn on secret scanning and push protection" json_to_api PATCH "repos/$repo" \
        '{"security_and_analysis": {"secret_scanning": {"status": "enabled"}, "secret_scanning_push_protection": {"status": "enabled"}}}'
    act "limit interactions to collaborators (6 months; renew)" json_to_api PUT "repos/$repo/interaction-limits" \
        '{"limit": "collaborators_only", "expiry": "six_months"}'
    act "require approval for workflows from all outside contributors" json_to_api PUT \
        "repos/$repo/actions/permissions/fork-pr-contributor-approval" '{"approval_policy": "all_external_contributors"}'

    say "3. ruleset \"$RULESET_NAME\" on main (checks: ${REQUIRED_CHECKS[*]})"
    if repo_exists "$repo" && gh api "repos/$repo/rulesets" --jq '.[].name' 2>/dev/null | grep -qxF "$RULESET_NAME"; then
        echo "  ok    exists"
    else
        act "create the ruleset" json_to_api POST "repos/$repo/rulesets" "$(ruleset_json)"
    fi

    say "4. labels"
    act "create the factory's labels" bash "$ROOT/scripts/create-labels.sh" "$repo"

    say "5. private repo $evals"
    if repo_exists "$evals"; then
        [ "$(gh api "repos/$evals" --jq .visibility)" = "private" ] || fail "$evals exists but isn't private: answer keys must stay sealed"
        echo "  ok    exists, private"
    else
        act "create private repo $evals" gh repo create "$evals" --private --add-readme \
            --description "Sealed eval sets and answer keys for $product; no agent access"
    fi
    if repo_exists "$evals"; then
        local others
        others="$(gh api "repos/$evals/collaborators" --jq ".[].login | select(. != \"$owner\")")"
        [ -z "$others" ] || echo "  WARN  $evals has other collaborators: $others (remove them: no agent may read answer keys)"
    fi

    if [ -n "$agent" ]; then
        say "6. agent account $agent (write on $repo only)"
        act "invite $agent to $repo with write access" json_to_api PUT "repos/$repo/collaborators/$agent" '{"permission": "push"}'
        echo "  then  accept the invitation as $agent (github.com/notifications or the repo page)"
    fi

    say "done"
    [ "$APPLY" -eq 1 ] || echo "  This was the plan. Run again with --apply to do it."
    echo "  Next: the factory side (sandbox, runner) is in docs/SETUP.md, steps 7-9."
}

# Sourced (by the tests), the script only defines its functions.
[[ "${BASH_SOURCE[0]}" == "$0" ]] || return 0
main "$@"
