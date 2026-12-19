#!/usr/bin/env bash
# Sourced by run.sh. Static checks of docs/HOW_IT_WORKS.md, the plain-language guide (#176): README
# links to it before its first section, it draws its diagrams in Mermaid (no ASCII art), each with
# prose beside it, its ticket-life diagram names every status label, and it stays free of code
# paths, config file names, CLI commands and class names (the reader needs none of them).
# shellcheck disable=SC2329,SC2016  # t_* run by name through check/refuses; awk code is single-quoted

# docs_readme_links <readme> <target>: the README links to <target> before its first '## ' heading
docs_readme_links() {
    awk -v t="$2" '
        /^## / { exit }
        index($0, "](" t ")") { found = 1 }
        END { exit !found }' "$1"
}

# docs_mermaid <guide> <min>: at least <min> ```mermaid blocks, no other code fence (no ASCII art),
# and every section (between headings) that holds a diagram also holds a line of prose
docs_mermaid() {
    awk -v min="$2" '
        function close_section() {
            if (diagrams > 0 && prose == 0) { print "a diagram without prose: " title; bad = 1 }
            diagrams = 0; prose = 0
        }
        BEGIN { title = "(top)" }
        infence {
            if ($0 ~ /^```[[:space:]]*$/) infence = 0
            next
        }
        /^```mermaid[[:space:]]*$/ { infence = 1; diagrams++; total++; next }
        /^```/ { print "a code fence that is not mermaid, line " NR; bad = 1; infence = 1; next }
        /^#+ / { close_section(); title = $0; next }
        /^[[:space:]]*$/ || /^[[:space:]]*\|/ || /^[[:space:]]*<!--/ { next }
        { prose++ }
        END {
            close_section()
            if (total < min) { print "only " total " mermaid diagrams, want " min; bad = 1 }
            exit bad
        }' "$1"
}

# docs_statuses <guide> <labels.yml>: every status:* label appears as a state in a stateDiagram block
docs_statuses() {
    local states names name missing=0
    states=$(awk '
        infence && /^```[[:space:]]*$/ { infence = 0; next }
        infence { if (state) print; next }
        /^```/ { infence = 1; state = 0 }
        /^```mermaid/ { getline; state = ($0 ~ /^[[:space:]]*stateDiagram/); if (state) print }' "$1")
    [ -n "$states" ] || { echo "no stateDiagram block"; return 1; }
    names=$(grep -o '"status:[a-z-]*"' "$2" | tr -d '"' | sed 's/^status://')
    [ -n "$names" ] || { echo "no status labels in $2"; return 1; }
    for name in $names; do
        if ! grep -Eq "(^|[^a-z-])${name}([^a-z-]|$)" <<<"$states"; then
            echo "status $name is not in the stateDiagram"; missing=1
        fi
    done
    return "$missing"
}

# docs_plain <guide>: no source path, no .cs/.yml/.json file name, no `factory <subcommand>`, no class name
docs_plain() {
    local bad=0
    local -a patterns=(
        '(^|[^A-Za-z0-9_.-])(src|tests|scripts|factory)/'
        '[A-Za-z0-9_*-]\.(cs|yml|json)([^A-Za-z0-9]|$)'
        '(^|[^A-Za-z0-9_-])factory (tick|stage|schedule|transition|command|judge|ops|merge-gate|deploy|ui|risk|watch|metrics|revision|status|summary|diagnose|board|product)([^A-Za-z0-9_-]|$)'
        '(CommandHandler|InjectionGate|MergeGate|MergeGateRun|OpsGuard|StageRunner|TransitionRules|RiskClassifier|IssueStage|DeployRun|Scheduler\.|IdeaChat|BudgetsConfig)'
    )
    for p in "${patterns[@]}"; do
        if grep -Enq "$p" "$1"; then
            grep -En "$p" "$1" | sed 's/^/forbidden: /'
            bad=1
        fi
    done
    return "$bad"
}

# docs_links_architecture <guide>: links to docs/ARCHITECTURE.md (relative from docs/)
docs_links_architecture() { grep -Eq '\]\((\./)?ARCHITECTURE\.md(#[^)]*)?\)' "$1"; }

# the checks refuse what they should: small bad guides in a temp dir
DOC_TMP="$TMP/docs"; mkdir -p "$DOC_TMP"
printf '# P\n\nSee [the guide](docs/HOW_IT_WORKS.md).\n\n## Principles\n' > "$DOC_TMP/readme-good.md"
printf '# P\n\nText.\n\n## Principles\n\nSee [the guide](docs/HOW_IT_WORKS.md).\n' > "$DOC_TMP/readme-late.md"
printf '# P\n\nText.\n\n## Principles\n' > "$DOC_TMP/readme-none.md"
check "docs: a README link above the first section is found" docs_readme_links "$DOC_TMP/readme-good.md" docs/HOW_IT_WORKS.md
refuses "docs: a README link only below the first section is refused" docs_readme_links "$DOC_TMP/readme-late.md" docs/HOW_IT_WORKS.md
refuses "docs: a README without the link is refused" docs_readme_links "$DOC_TMP/readme-none.md" docs/HOW_IT_WORKS.md

printf '## A\n\nWhat A shows.\n\n```mermaid\nflowchart LR\n  a --> b\n```\n\n## B\n\n```mermaid\nflowchart LR\n  c --> d\n```\n\nWhat B shows.\n' > "$DOC_TMP/two.md"
check "docs: two diagrams with prose pass a minimum of two" docs_mermaid "$DOC_TMP/two.md" 2
refuses "docs: two diagrams fail a minimum of eight" docs_mermaid "$DOC_TMP/two.md" 8
printf '## A\n\n```mermaid\nflowchart LR\n  a --> b\n```\n\n## B\n\nText.\n' > "$DOC_TMP/bare.md"
refuses "docs: a diagram with no prose in its section is refused" docs_mermaid "$DOC_TMP/bare.md" 1
printf '## A\n\nText.\n\n```mermaid\nflowchart LR\n  a --> b\n```\n\n```\nidea --> plan\n```\n' > "$DOC_TMP/ascii.md"
refuses "docs: an ASCII-art code fence is refused" docs_mermaid "$DOC_TMP/ascii.md" 1

printf '  - {name: "status:proposed", color: "x"}\n  - {name: "status:in-dev", color: "x"}\n  - {name: "status:ready", color: "x"}\n' > "$DOC_TMP/labels.yml"
printf '## L\n\nText.\n\n```mermaid\nstateDiagram-v2\n  [*] --> proposed\n  state "in-dev" as in_dev\n  proposed --> ready\n  ready --> in_dev\n```\n' > "$DOC_TMP/states-good.md"
printf '## L\n\nText.\n\n```mermaid\nstateDiagram-v2\n  [*] --> proposed\n  proposed --> ready\n```\n\nin-dev named in prose only.\n' > "$DOC_TMP/states-missing.md"
printf '## L\n\nText.\n\n```mermaid\nstateDiagram-v2\n  [*] --> proposed\n  state "ready-to-merge" as rtm\n  state "in-dev" as d\n  proposed --> rtm\n```\n' > "$DOC_TMP/states-prefix.md"
check "docs: a stateDiagram with every status passes" docs_statuses "$DOC_TMP/states-good.md" "$DOC_TMP/labels.yml"
refuses "docs: a status missing from the stateDiagram is refused" docs_statuses "$DOC_TMP/states-missing.md" "$DOC_TMP/labels.yml"
refuses "docs: ready-to-merge doesn't count as ready" docs_statuses "$DOC_TMP/states-prefix.md" "$DOC_TMP/labels.yml"

printf 'The tick moves the ticket. See [details](ARCHITECTURE.md).\n' > "$DOC_TMP/plain.md"
printf 'Run factory tick to move it.\n' > "$DOC_TMP/cli.md"
printf 'It lives in src/Factory.Core.\n' > "$DOC_TMP/src.md"
printf 'The limits are in budgets.yml.\n' > "$DOC_TMP/yml.md"
printf 'The MergeGate holds it.\n' > "$DOC_TMP/class.md"
check "docs: plain prose passes" docs_plain "$DOC_TMP/plain.md"
refuses "docs: a 'factory tick' line is refused" docs_plain "$DOC_TMP/cli.md"
refuses "docs: a src/ path is refused" docs_plain "$DOC_TMP/src.md"
refuses "docs: a .yml file name is refused" docs_plain "$DOC_TMP/yml.md"
refuses "docs: a class name is refused" docs_plain "$DOC_TMP/class.md"
check "docs: a link to ARCHITECTURE.md is found" docs_links_architecture "$DOC_TMP/plain.md"
refuses "docs: a guide without the ARCHITECTURE.md link is refused" docs_links_architecture "$DOC_TMP/cli.md"

# the guide itself
GUIDE="$ROOT/docs/HOW_IT_WORKS.md"
t_guide_exists() { [ -s "$GUIDE" ]; }
check "docs: docs/HOW_IT_WORKS.md exists" t_guide_exists
check "docs: README links to the guide above its first section" docs_readme_links "$ROOT/README.md" docs/HOW_IT_WORKS.md
check "docs: the guide has at least eight Mermaid diagrams, each with prose, and no ASCII art" docs_mermaid "$GUIDE" 8
check "docs: the ticket-life stateDiagram names every status label" docs_statuses "$GUIDE" "$ROOT/factory/config/labels.yml"
check "docs: the guide names no code path, config file, CLI command or class" docs_plain "$GUIDE"
check "docs: the guide links to ARCHITECTURE.md for details" docs_links_architecture "$GUIDE"
