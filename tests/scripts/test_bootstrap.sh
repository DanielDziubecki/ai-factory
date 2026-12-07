#!/usr/bin/env bash
# Sourced by run.sh. Tests scripts/bootstrap-product.sh without touching GitHub.
# shellcheck disable=SC2329,SC2016  # t_* run by name through check/refuses; single-quoted code runs via eval

bs() { (
    # shellcheck source=/dev/null
    source "$ROOT/scripts/bootstrap-product.sh"
    "$@"
); }
# a sample plan: the real one lives in the product repo, not in ai-factory
PLAN="$TMP/PRODUCT_PLAN.md"
printf '# Product plan: Sample\n\n## One-liner\nA sample product that proves the bootstrap works.\n\n## Problem\nNone.\n' > "$PLAN"

check "product name job-radar is valid" bs valid_product job-radar
refuses "product name with .. is refused" bs valid_product ../x
check "agent login ddagents-ai is valid" bs valid_login ddagents-ai
refuses "agent login with ; is refused" bs valid_login 'a;b'

t_desc() { [ "$(bs plan_description "$PLAN")" = "A sample product that proves the bootstrap works." ]; }
# Job Radar's one-liner wraps over two lines, with Windows line endings: it was cut at the first
printf '# P\r\n\r\n## One-liner\r\nA personal agent that reads offers,\r\npicks the few that fit.\r\n\r\n## Problem\r\nx\r\n' > "$TMP/wrapped.md"
t_desc_wrapped() { [ "$(bs plan_description "$TMP/wrapped.md")" = "A personal agent that reads offers, picks the few that fit." ]; }
check "a one-liner over two lines (CRLF) becomes one description" t_desc_wrapped
t_noreply() { [ "$(bs noreply_email 15378021 DanielDziubecki)" = "15378021+DanielDziubecki@users.noreply.github.com" ]; }
check "commits use the owner's GitHub noreply address" t_noreply
check "the repo description is the plan's one-liner" t_desc

t_tree() {
    local d="$TMP/tree"; rm -rf "$d"; mkdir -p "$d"
    bs build_initial_tree "$d" DanielDziubecki "$PLAN"
    [ -f "$d/.github/workflows/ci.yml" ] || { echo "ci.yml missing"; return 1; }
    for wf in factory-risk.yml factory-stage.yml; do
        [ ! -e "$d/.github/workflows/$wf" ] || { echo "$wf copied"; return 1; }
    done
    [ -f "$d/.github/workflows/factory-commands.yml" ] || { echo "factory-commands.yml missing"; return 1; }
    ! grep -v '^[[:space:]]*#' "$d/.github/CODEOWNERS" | grep -q '@OWNER' || { echo "@OWNER left in a rule"; return 1; }
    ! grep '^[[:space:]]*#' "$d/.github/CODEOWNERS" | grep -q '@DanielDziubecki' || { echo "a comment was rewritten"; return 1; }
    grep -q '@DanielDziubecki' "$d/.github/CODEOWNERS" || { echo "owner missing"; return 1; }
    cmp -s "$PLAN" "$d/docs/PRODUCT_PLAN.md" || { echo "plan differs"; return 1; }
    grep -qx 'private/' "$d/.gitignore" && grep -qx 'profile.md' "$d/.gitignore"
}
check "first content: template without unsafe workflows, owner set, plan, private/ ignored" t_tree

t_ruleset() {
    bs ruleset_json | python3 -c '
import json, sys
r = json.load(sys.stdin)
assert r["enforcement"] == "active" and r["bypass_actors"] == [], r
types = {x["type"] for x in r["rules"]}
assert {"deletion", "non_fast_forward", "pull_request", "required_status_checks"} <= types, types
checks = [c["context"] for x in r["rules"] if x["type"] == "required_status_checks" for c in x["parameters"]["required_status_checks"]]
assert checks == ["check", "secrets"], checks'
}
check "the ruleset is valid JSON: active, no bypass, checks check and secrets" t_ruleset

t_act_plan() { bs eval 'APPLY=0; act "touch a file" touch "$TMP/acted"'; [ ! -e "$TMP/acted" ]; }
check "act only shows the command without --apply" t_act_plan
t_act_apply() { bs eval 'APPLY=1; act "touch a file" touch "$TMP/acted2"'; [ -e "$TMP/acted2" ]; }
check "act runs the command with --apply" t_act_apply

# The whole plan run against a fake gh: reads answer "nothing exists yet", writes are recorded.
t_plan_writes_nothing() {
    local bin="$TMP/fakegh" log="$TMP/gh.log"; mkdir -p "$bin"; : > "$log"
    cat > "$bin/gh" <<'GH'
#!/usr/bin/env bash
echo "$*" >> "$GH_LOG"
case "$*" in
    "api user --jq .login") echo DanielDziubecki ;;
    "api user --jq .id") echo 15378021 ;;
    "repo create"*|*"-X "*|"label create"*) echo WRITE >> "$GH_LOG"; exit 0 ;;
    *) exit 1 ;;   # every repo lookup: not found
esac
GH
    chmod +x "$bin/gh"
    PATH="$bin:$PATH" GH_LOG="$log" bash "$ROOT/scripts/bootstrap-product.sh" job-radar --plan "$PLAN" --agent ddagents-ai > "$TMP/plan.out" 2>&1 || { cat "$TMP/plan.out"; return 1; }
    ! grep -q WRITE "$log" || { echo "plan mode wrote:"; cat "$log"; return 1; }
    grep -q "would create public repo DanielDziubecki/job-radar" "$TMP/plan.out" \
        && grep -q "would create private repo DanielDziubecki/job-radar-evals" "$TMP/plan.out" \
        && grep -q "would invite ddagents-ai" "$TMP/plan.out"
}
check "plan mode (no --apply) makes no write call to GitHub" t_plan_writes_nothing

refuses "an agent login equal to the owner is refused" bash -c 'PATH="$1:$PATH" GH_LOG=/dev/null bash "$2" job-radar --plan "$3" --agent DanielDziubecki' _ "$TMP/fakegh" "$ROOT/scripts/bootstrap-product.sh" "$PLAN"
refuses "a new repo without --plan is refused" bash -c 'PATH="$1:$PATH" GH_LOG=/dev/null bash "$2" job-radar' _ "$TMP/fakegh" "$ROOT/scripts/bootstrap-product.sh"
printf '# no one-liner here\n' > "$TMP/bad-plan.md"
refuses "a plan without a One-liner section is refused" bash -c 'PATH="$1:$PATH" GH_LOG=/dev/null bash "$2" job-radar --plan "$3"' _ "$TMP/fakegh" "$ROOT/scripts/bootstrap-product.sh" "$TMP/bad-plan.md"
