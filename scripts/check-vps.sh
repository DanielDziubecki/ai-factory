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
[[ $(id -u) -eq 0 ]] && note "Running as root: run this as your admin user (dev)" || ok "Running as $(whoami)"

section "Tools"
export PATH="$HOME/.local/bin:$HOME/.dotnet:$PATH"
for t in git curl jq docker gh dotnet node npm; do
  have "$t" && ok "$t: $($t --version 2>/dev/null | head -1)" || bad "$t not found"
done
if have dotnet; then
  dotnet --list-sdks 2>/dev/null | grep -q '^10\.' && ok ".NET 10 SDK installed" || bad ".NET 10 SDK missing (dotnet --list-sdks)"
fi
for t in pi claude; do
  have "$t" && ok "$t: $($t --version 2>/dev/null | head -1)" || bad "$t not found (ADR-010; scripts/vps-setup.sh tools)"
done
for t in locus hc tailscale gitleaks; do
  have "$t" && ok "$t present" || note "$t not found (optional or install later)"
done

section "Docker"
if have docker; then
  docker info >/dev/null 2>&1 && ok "docker daemon reachable as $(whoami)" || bad "docker daemon not reachable as $(whoami)"
fi

section "Sandboxes (ADR-011)"
if have incus; then
  if incus list --format csv -c n,config:user.factory.product >/dev/null 2>&1; then
    boxes=$(incus list --format csv -c n,config:user.factory.product | awk -F, '$2 != "" {print $1}' | tr '\n' ' ')
    [[ -n "$boxes" ]] && ok "product sandboxes: $boxes" || note "no product sandbox yet (scripts/sandbox.sh create <product>)"
    [[ "$(incus network get incusbr0 security.acls 2>/dev/null)" == "sandbox-egress" ]] \
      && ok "sandbox network locked down" || bad "sandbox network is open (sudo bash scripts/sandbox.sh lockdown)"
  else
    note "cannot read Incus as $(whoami) (log in again after install adds you to incus-admin)"
  fi
else
  note "Incus not installed yet (sudo bash scripts/sandbox.sh install)"
fi

section "GitHub"
if have gh; then
  gh auth status >/dev/null 2>&1 && ok "gh authenticated" || bad "gh not authenticated (gh auth login)"
fi
ls -d "$HOME"/actions-runner* >/dev/null 2>&1 && ok "actions runner directory found" || note "no self-hosted runner installed yet (Phase 1)"

section "Subscription logins (values are never printed; ADR-010)"
have claude && { claude auth status --text >/dev/null 2>&1 && ok "Claude Code logged in" || note "Claude Code not logged in (scripts/logins.sh)"; }
have pi && { pi auth check --provider openai-codex >/dev/null 2>&1 && ok "ChatGPT logged in in Pi" || note "ChatGPT not logged in in Pi (scripts/logins.sh)"; }

section "Network exposure"
if have ss; then
  public=$(ss -tlnH 2>/dev/null | awk '{print $4}' | grep -vE '^(127\.|\[::1\]|100\.)' | sort -u | tr '\n' ' ')
  echo "  listening on all or public addresses: ${public:-none}"
  echo "  (listening is not reachable: the firewall decides who gets through, see below)"
  [[ -z "$public" || "$public" =~ ^(0\.0\.0\.0:22\ |\*:22\ |\[::\]:22\ )+$ ]] && ok "only SSH listens (or nothing)" || note "review the ports above: only SSH should listen beyond loopback and Tailscale"
fi
if have ufw; then
  if rules=$(sudo -n ufw status 2>/dev/null); then
    grep -q "Status: active" <<<"$rules" && ok "firewall active" || bad "firewall inactive (scripts/vps-setup.sh base)"
    if grep -qE '^(OpenSSH|22(/tcp)?)[[:space:]]+ALLOW' <<<"$rules"; then
      note "SSH is allowed from anywhere (ADR-009: run scripts/vps-setup.sh tailnet-only)"
    elif grep -qE '22/tcp on tailscale0[[:space:]]+ALLOW' <<<"$rules"; then
      ok "SSH allowed only on Tailscale"
    else
      note "no SSH rule found: check sudo ufw status verbose"
    fi
  else
    note "firewall rules unreadable without sudo: whether SSH is public is UNKNOWN (sudo bash scripts/check-vps.sh, or sudo ufw status verbose)"
  fi
fi

section "Summary"
echo "  pass=$pass warn=$warn fail=$fail"
(( fail == 0 ))
