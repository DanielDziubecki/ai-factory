#!/usr/bin/env bash
# Sourced by run.sh. Static checks of the workflows: GitHub text must never reach a `run:` script
# through ${{ }} (AGENTS.md rule 5), and factory-commands.yml keeps its brakes (ADR-014).
# shellcheck disable=SC2329,SC2016  # t_* run by name through check/refuses; awk code is single-quoted

# no_expression_in_run <file...>: fails, naming the line, when a run: script holds ${{
no_expression_in_run() {
    awk '
        FNR == 1 { inrun = 0 }
        /^[[:space:]]*(- )?run:/ {
            ind = match($0, /[^ -]/); inrun = 1
            if ($0 ~ /\$\{\{/) { print FILENAME ":" FNR; bad = 1 }
            next
        }
        inrun {
            if ($0 ~ /^[[:space:]]*$/) next
            if (match($0, /[^ ]/) <= ind) inrun = 0
            else if ($0 ~ /\$\{\{/) { print FILENAME ":" FNR; bad = 1 }
        }
        END { exit bad }' "$@"
}

WF_TMP="$TMP/wf"; mkdir -p "$WF_TMP"
printf 'jobs:\n  a:\n    steps:\n      - run: |\n          echo "${{ github.event.comment.body }}"\n' > "$WF_TMP/bad.yml"
printf 'jobs:\n  a:\n    steps:\n      - name: x\n        env:\n          B: ${{ github.event.comment.body }}\n        run: |\n          echo "$B"\n' > "$WF_TMP/good.yml"
refuses "an expression inside a run: script is found" no_expression_in_run "$WF_TMP/bad.yml"
check "an expression in env: is fine" no_expression_in_run "$WF_TMP/good.yml"

t_all_workflows() {
    no_expression_in_run "$ROOT"/.github/workflows/*.yml "$ROOT"/templates/product-repo/.github/workflows/*.yml
}
check "no workflow puts \${{ }} inside a run: script" t_all_workflows

CMD_WF="$ROOT/templates/product-repo/.github/workflows/factory-commands.yml"
t_cmd_created_only() { grep -qx '    types: \[created\]' "$CMD_WF" && ! grep -q 'edited' "$CMD_WF"; }
check "factory-commands runs on new comments only, never edits" t_cmd_created_only
t_cmd_no_token() { grep -qx 'permissions: {}' "$CMD_WF"; }
check "factory-commands gives the job no GITHUB_TOKEN rights" t_cmd_no_token
t_cmd_no_checkout() { ! grep -q 'actions/checkout' "$CMD_WF" && ! grep -q 'uses:' "$CMD_WF"; }
check "factory-commands checks nothing out and uses no action" t_cmd_no_checkout
t_cmd_guards() {
    grep -q "github.ref == 'refs/heads/main'" "$CMD_WF" \
        && grep -q "contains(fromJSON(vars.FACTORY_HUMANS || '\[\]'), github.event.comment.user.login)" "$CMD_WF" \
        && grep -q 'group: issue-\${{ github.event.issue.number }}' "$CMD_WF" \
        && grep -q 'cancel-in-progress: false' "$CMD_WF"
}
check "factory-commands: main only, FACTORY_HUMANS only, one run per issue" t_cmd_guards
t_cmd_body_on_stdin() { grep -q '"\$BODY" | dotnet run --no-build' "$CMD_WF" && grep -q -- '--body -' "$CMD_WF" && grep -q -- '--repo "\$REPO"' "$CMD_WF"; }
check "factory-commands passes the comment on stdin and names the repo" t_cmd_body_on_stdin
t_build_retry() { for f in "$CMD_WF" "$ROOT/templates/product-repo/.github/workflows/factory-tick.yml"; do grep -q 'for i in 1 2 3; do dotnet build src/Factory.Cli -v q && break' "$f" && grep -q 'dotnet run --no-build' "$f" || return 1; done; }
check "factory-commands and factory-tick build with retries before they run (ADR-126)" t_build_retry
# One `dotnet run` per workflow and no escaped pipe: a merged edit once left two commands glued
# on one line, `-- \| dotnet run ...`, which passes "|" to the CLI as an argument.
t_one_run() { for f in "$CMD_WF" "$ROOT/templates/product-repo/.github/workflows/factory-tick.yml"; do [ "$(grep -c "dotnet run" "$f")" = 1 ] && ! grep -q '\\|' "$f" || return 1; done; }
check "factory-commands and factory-tick run the CLI once, with no glued second command" t_one_run
# The factory repo runs the same file for factory-self (ADR-128): a copy that drifts from the
# template would skip the template's checks.
t_self_copy() { cmp -s <(tr -d "\r" < "$CMD_WF") <(tr -d "\r" < "$ROOT/.github/workflows/factory-commands.yml"); }
check "the factory repo's factory-commands.yml is the template's, byte for byte (ADR-128)" t_self_copy

TICK_WF="$ROOT/templates/product-repo/.github/workflows/factory-tick.yml"
t_tick_triggers() {
    awk '/^on:/{on=1; next} on && /^[^ ]/{on=0} on && /^  [a-z_]+:/{print $1}' "$TICK_WF" | sort | tr '\n' ' ' | grep -qx 'schedule: workflow_dispatch: '
}
check "factory-tick runs on a schedule or by hand only, never on GitHub text" t_tick_triggers
t_tick_no_token() { grep -qx 'permissions: {}' "$TICK_WF" && ! grep -q 'actions/checkout' "$TICK_WF" && ! grep -q 'uses:' "$TICK_WF"; }
check "factory-tick gives the job no GITHUB_TOKEN rights and checks nothing out" t_tick_no_token
t_tick_guards() {
    grep -q "if: github.ref == 'refs/heads/main'" "$TICK_WF" \
        && grep -q 'group: factory-tick$' "$TICK_WF" \
        && grep -q 'cancel-in-progress: false' "$TICK_WF" \
        && grep -q -- 'tick --root "\$root" --product "\$product" --repo "\$REPO" --apply' "$TICK_WF"
}
check "factory-tick: main only, one at a time, names its repo" t_tick_guards
