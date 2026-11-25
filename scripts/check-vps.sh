#!/usr/bin/env bash
# shellcheck disable=SC2015,SC1091  # ok()/note() always succeed, so A && B || C is safe here
# Read-only readiness check for the factory VPS. Changes nothing.
# Usage (on the VPS): bash check-vps.sh
set -uo pipefail

pass=0; fail=0; warn=0
ok()   { printf '  \033[32mOK\033[0m    %s\n' "$*"; pass=$((pass+1)); }
bad()  { printf '  \033[31mFAIL\033[0m  %s\n' "$*"; fail=$((fail+1)); }
note() { printf '  \033[33mWARN\033[0m  %s\n' "$*"; warn=$((warn+1)); }
have() { command -v "$1" >/dev/null 2>&1; }
section() { printf '\n== %s ==\n' "$*"; }

section "System"
. /etc/os-release 2>/dev/null && ok "OS: ${PRETTY_NAME:-unknown}"
mem_gb=$(awk '/MemTotal/ {printf "%.1f", $2/1024/1024}' /proc/meminfo)
awk -v m="$mem_gb" 'BEGIN{exit !(m>=8)}' && ok "RAM ${mem_gb} GB" || note "RAM ${mem_gb} GB (8+ GB recommended once Grafana/Langfuse run here)"
disk_free=$(df -BG --output=avail / | tail -1 | tr -dc '0-9')
(( disk_free >= 30 )) && ok "Free disk ${disk_free} GB" || note "Free disk ${disk_free} GB (30+ GB recommended)"
[[ $(id -u) -eq 0 ]] && note "Running as root: create and use a dedicated 'factory' user" || ok "Running as $(whoami)"
id factory >/dev/null 2>&1 && ok "User 'factory' exists" || note "User 'factory' does not exist yet"

section "Tools"
for t in git curl jq docker gh dotnet node npm; do
  have "$t" && ok "$t: $($t --version 2>/dev/null | head -1)" || bad "$t not found"
done
if have dotnet; then
  dotnet --list-sdks 2>/dev/null | grep -q '^10\.' && ok ".NET 10 SDK installed" || bad ".NET 10 SDK missing (dotnet --list-sdks)"
fi
for t in claude codex; do
  have "$t" && ok "$t: $($t --version 2>/dev/null | head -1)" || bad "$t CLI not found"
done
for t in locus herdr pi tailscale gitleaks; do
  have "$t" && ok "$t present" || note "$t not found (optional or install later)"
done

section "Docker"
if have docker; then
  docker info >/dev/null 2>&1 && ok "docker daemon reachable as $(whoami)" || bad "docker daemon not reachable as $(whoami)"
  docker info 2>/dev/null | grep -qi rootless && ok "docker is rootless" || note "docker is not rootless (see DECISIONS O-3)"
fi

section "GitHub"
if have gh; then
  gh auth status >/dev/null 2>&1 && ok "gh authenticated" || bad "gh not authenticated (gh auth login)"
fi
ls -d "$HOME"/actions-runner* >/dev/null 2>&1 && ok "actions runner directory found" || note "no self-hosted runner installed yet (Phase 1)"

section "Agent auth (values are never printed)"
[[ -n "${ANTHROPIC_API_KEY:-}" ]] && ok "ANTHROPIC_API_KEY is set (needed for claude --bare)" || note "ANTHROPIC_API_KEY not set in this shell (claude --bare needs it, see DECISIONS O-1)"
[[ -n "${OPENAI_API_KEY:-}" || -f "$HOME/.codex/auth.json" ]] && ok "Codex credentials present" || note "no Codex credentials found"

section "Network exposure"
if have ss; then
  public=$(ss -tlnH 2>/dev/null | awk '{print $4}' | grep -vE '^(127\.|\[::1\]|100\.)' | sort -u | tr '\n' ' ')
  echo "  listening on non-loopback/non-tailscale: ${public:-none}"
  [[ -z "$public" || "$public" =~ ^(0\.0\.0\.0:22\ |\*:22\ |\[::\]:22\ )+$ ]] && ok "only SSH exposed (or nothing)" || note "review the ports above: only SSH/Tailscale should be public"
fi
have ufw && { sudo -n ufw status 2>/dev/null | head -1 || note "cannot read ufw status without sudo"; }

section "Summary"
echo "  pass=$pass warn=$warn fail=$fail"
(( fail == 0 ))
