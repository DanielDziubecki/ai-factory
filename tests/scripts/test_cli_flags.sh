#!/usr/bin/env bash
# Sourced by run.sh. The CLI's option parser (src/Factory.Cli/Program.cs ParseOptions) takes the next
# argument as the value of every --option that is not in its Flags set. An option a command only
# tests for presence (o.ContainsKey("x")) and never reads a value of is a flag, so it must be in
# Flags; otherwise `deploy --check --root DIR` reads "--root" as --check's value and fails on DIR.
# shellcheck disable=SC2329  # t_* run by name through check

cli_flag_gaps() {
    local cli="$ROOT/src/Factory.Cli" flags presence valued key gaps=""
    flags="$(grep -oE 'HashSet<string> Flags = new\(StringComparer\.Ordinal\) \{[^}]*\}' "$cli/Program.cs" | grep -oE '"--[a-z-]+"' | tr -d '"')"
    presence="$(grep -rhoE 'ContainsKey\("[a-z-]+"\)' "$cli"/*.cs | grep -oE '"[a-z-]+"' | tr -d '"' | sort -u)"
    valued="$(grep -rhoE 'GetValueOrDefault\("[a-z-]+"|Require\(o, "[a-z-]+"\)|TryGetValue\("[a-z-]+"|o\["[a-z-]+"\]' "$cli"/*.cs | grep -oE '"[a-z-]+"' | tr -d '"' | sort -u)"
    [ -n "$flags" ] && [ -n "$presence" ] || { echo "could not read Flags or the options"; return 1; }
    for key in $presence; do
        grep -qx "$key" <<<"$valued" && continue
        grep -qx -- "--$key" <<<"$flags" || gaps="$gaps --$key"
    done
    [ -z "$gaps" ] || { echo "tested for presence, read for no value, missing from Flags:$gaps"; return 1; }
}
check "every presence-only CLI option is a flag (deploy --check, --retry, …)" cli_flag_gaps
