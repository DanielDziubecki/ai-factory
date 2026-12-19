#!/usr/bin/env bash
# shellcheck disable=SC2016  # single-quoted commands are expanded later, as the target user
# Sets up the factory VPS (Ubuntu 24.04) once, for every product. See docs/SETUP.md.
# Agents never work here: each product gets its own sandbox (scripts/sandbox.sh, ADR-011).
#
# Run as root, one section at a time, from your computer:
#   ssh vps 'bash -s -- <section>' < scripts/vps-setup.sh
# Sections, in order: base user docker tools repos check harden.
# ssh-access is only for servers whose AllowUsers leaves dev out. Run it yourself, before harden.
# tailnet-only (F1) closes SSH to the internet. Run it yourself, after harden.
#
# Every section checks before it changes anything, so running it again is safe.
# Logins (Claude, ChatGPT in Pi, GitHub) are never done here: `check` lists what is left for you.
# The same user, docker and tools sections build the inside of every sandbox (DEV_USER=agent).
set -euo pipefail

DEV_USER="${DEV_USER:-dev}"
FACTORY_REPO="${FACTORY_REPO:-DanielDziubecki/ai-factory}"
DOTNET_CHANNEL="10.0"
PI_VERSION="1.10.0"   # Pi, pinned (ADR-100); the factory's own sandbox runs it, and it has the Qwen Token Plan provider
# both end up inside shell code and regular expressions, so only plain values are accepted
[[ "$DEV_USER" =~ ^[a-z_][a-z0-9_-]{0,31}$ ]] || { echo "DEV_USER must be a plain user name" >&2; exit 2; }
[[ "$FACTORY_REPO" =~ ^[A-Za-z0-9-]+/[A-Za-z0-9_][A-Za-z0-9_.-]*$ ]] || { echo "FACTORY_REPO must be owner/name" >&2; exit 2; }

say() { printf '\n== %s\n' "$*"; }
need_root() { [ "$(id -u)" -eq 0 ] || { echo "run this as root" >&2; exit 1; }; }
as_dev() { sudo -u "$DEV_USER" -H bash -lc "cd ~ || exit 1; $*"; }
has() { command -v "$1" >/dev/null 2>&1; }

# Tailscale gives every device an address in these ranges (IPv4 100.64.0.0/10, IPv6 fd7a:115c:a1e0::/48).
TAILNET_FROM='(100\.(6[4-9]|[7-9][0-9]|1[01][0-9]|12[0-7])\.[0-9]+\.[0-9]+|fd7a:115c:a1e0:[0-9a-fA-F:]*)'

# True if the dev user logged in with a key after SSH's settings last changed, from an address
# matching $1 (default: any). A real login is the only proof that covers allow and deny lists,
# groups and keys. _UID=0 stops forged entries.
dev_login_proven() {
    local changed from="${1:-[^ ]+}"
    # called as a condition, so errexit is off here: a stat failure must fail the proof itself
    changed="$(stat -c %Y /etc/ssh/sshd_config /etc/ssh/sshd_config.d /etc/ssh/sshd_config.d/* | sort -n | tail -n 1)" || return 1
    [ -n "$changed" ] || return 1
    # not grep -q: it stops reading early, which pipefail would report as a failure
    journalctl -q -o cat --since "@$changed" _UID=0 _COMM=sshd \
        | grep -E "^Accepted publickey for $DEV_USER from $from " >/dev/null
}

# True if `ufw show added` output ($1) has any rule letting SSH in (public or tailnet-only).
ssh_rule_present() { grep -qE '^ufw allow (in )?(OpenSSH|22(/tcp)?)( |$)| port 22( |$)' <<<"$1"; }

# The rules in `ufw show added` output ($1) that let SSH in from anywhere, not only on tailscale0.
public_ssh_rules() { grep -E '^ufw allow (in )?(OpenSSH|22(/tcp)?)( |$)| port 22( |$)' <<<"$1" | grep -v ' on tailscale0 ' || true; }

# Base packages, a firewall that only lets SSH in, automatic security updates. Running it again
# never widens SSH: once a rule for it exists (tailnet-only narrows it), it stays as it is.
section_base() {
    say "base packages"
    export DEBIAN_FRONTEND=noninteractive
    apt-get update -q
    apt-get install -y -q git make curl ca-certificates tmux gh ufw unattended-upgrades nano
    say "firewall: deny incoming by default, allow SSH"
    ufw default deny incoming
    ufw default allow outgoing
    if ssh_rule_present "$(ufw show added)"; then
        echo "  an SSH rule exists already; leaving it as it is"
    else
        ufw allow OpenSSH
    fi
    ufw --force enable
}

# Your everyday user. It logs in with the same key as root and can use sudo.
section_user() {
    if id "$DEV_USER" >/dev/null 2>&1; then
        say "user $DEV_USER exists"
    else
        say "creating user $DEV_USER"
        adduser --disabled-password --gecos "" "$DEV_USER"
    fi
    usermod -aG sudo "$DEV_USER"
    install -d -m 700 -o "$DEV_USER" -g "$DEV_USER" "/home/$DEV_USER/.ssh"
    if [ -s /root/.ssh/authorized_keys ] && [ ! -s "/home/$DEV_USER/.ssh/authorized_keys" ]; then
        install -m 600 -o "$DEV_USER" -g "$DEV_USER" /root/.ssh/authorized_keys "/home/$DEV_USER/.ssh/authorized_keys"
        say "copied root's SSH key to $DEV_USER"
    fi
}

# Docker. Membership of the docker group equals root on this machine.
section_docker() {
    if has docker; then
        say "docker already installed: $(docker --version)"
    else
        say "installing Docker"
        curl -fsSL https://get.docker.com | sh
    fi
    usermod -aG docker "$DEV_USER"
}

# Everything installed for the user, without sudo: .NET (ADR-008), Pi and Claude Code (ADR-010),
# Herdr's server part. Node is for Pi and its packages.
section_tools() {
    if ! has node || [ "$(node -p 'process.versions.node.split(".")[0]')" -lt 22 ]; then
        say "installing Node 22"
        curl -fsSL https://deb.nodesource.com/setup_22.x | bash -
        apt-get install -y -q nodejs
    fi
    say "user tools for $DEV_USER"
    as_dev '
        set -euo pipefail
        grep -q "HOME/.local/bin" ~/.bashrc || echo "export PATH=\"\$HOME/.local/bin:\$PATH\"" >> ~/.bashrc
        grep -q "DOTNET_ROOT" ~/.profile || printf "%s\n" "export DOTNET_ROOT=\"\$HOME/.dotnet\"" "export PATH=\"\$DOTNET_ROOT:\$PATH\"" "export DOTNET_CLI_TELEMETRY_OPTOUT=1" >> ~/.profile
        # `ssh host cmd` starts no login shell, so ~/.profile is skipped; ~/.bashrc is read, but
        # Ubuntu'"'"'s returns early for non-interactive shells. So the same lines go at its top.
        if ! grep -q "ai-factory: tools on PATH" ~/.bashrc 2>/dev/null; then
            { printf "%s\n" "# ai-factory: tools on PATH, also for non-interactive ssh (kept above the interactive guard)" "export DOTNET_ROOT=\"\$HOME/.dotnet\"" "export PATH=\"\$HOME/.local/bin:\$DOTNET_ROOT:\$PATH\"" "export DOTNET_CLI_TELEMETRY_OPTOUT=1" ""; cat ~/.bashrc 2>/dev/null; } > ~/.bashrc.new && mv ~/.bashrc.new ~/.bashrc
        fi
        export PATH="$HOME/.local/bin:$HOME/.dotnet:$PATH"
        if ! dotnet --list-sdks 2>/dev/null | grep -q "^'"${DOTNET_CHANNEL%%.*}"'\."; then
            installer="$(mktemp)"
            curl -fsSL https://dot.net/v1/dotnet-install.sh -o "$installer"
            bash "$installer" --channel '"$DOTNET_CHANNEL"' --install-dir ~/.dotnet
            rm -f "$installer"
        fi
        npm config set prefix ~/.local
        # Pi pinned (ADR-100): 1.10.0 has the Qwen Token Plan provider; a sandbox on another version is moved to it
        [ "$(pi --version 2>/dev/null)" = "'"$PI_VERSION"'" ] || npm install -g --ignore-scripts "@earendil-works/pi-coding-agent@'"$PI_VERSION"'"
        command -v claude >/dev/null || curl -fsSL https://claude.ai/install.sh | bash
        command -v hc >/dev/null || curl -fsSL https://releases.herdr.dev/core/install.sh | sh
    '
}

# The factory repo, public (ADR-014), so cloned without a login. Product repos live in their
# sandboxes.
section_repos() {
    say "the factory repo for $DEV_USER"
    as_dev "
        set -euo pipefail
        mkdir -p ~/src
        [ -d ~/src/${FACTORY_REPO#*/}/.git ] || git clone -q https://github.com/$FACTORY_REPO.git ~/src/${FACTORY_REPO#*/}
    "
}

# Shows what is installed and what you still have to do yourself.
section_check() {
    say "installed for $DEV_USER"
    as_dev '
        export PATH="$HOME/.local/bin:$HOME/.dotnet:$PATH"
        for tool in git make tmux gh docker dotnet node pi claude hc; do
            if command -v "$tool" >/dev/null; then printf "  ok       %s\n" "$tool"; else printf "  missing  %s\n" "$tool"; fi
        done
        docker info >/dev/null 2>&1 && echo "  ok       docker daemon reachable" || echo "  check    docker daemon (log out and back in after the docker section)"
    '
    say "your steps as $DEV_USER: 'done' is finished, 'todo' is left for you"
    as_dev 'export PATH="$HOME/.local/bin:$PATH"; claude auth status --text >/dev/null 2>&1' \
        && echo "  done     Claude login" || echo "  todo     claude            (log in with your subscription)"
    as_dev 'gh auth status >/dev/null 2>&1' \
        && echo "  done     GitHub login (optional for $DEV_USER)" || echo "  note     no GitHub login: fine, the factory repo is public (ADR-014)"
    as_dev 'export PATH="$HOME/.local/bin:$PATH"; pi auth check --provider openai-codex >/dev/null 2>&1' \
        && echo "  done     ChatGPT in Pi" || echo "  todo     pi auth login openai-codex --no-browser"
    echo "           (bash scripts/logins.sh, as $DEV_USER, runs every login above)"
    passwd -S "$DEV_USER" | grep -q " P " \
        && echo "  done     $DEV_USER has a password" || echo "  todo     as root: passwd $DEV_USER   (needed for sudo, and before harden)"
    as_dev "[ -d ~/src/${FACTORY_REPO#*/}/.git ]" \
        && echo "  done     the factory repo in ~/src" || echo "  todo     the repos section"
    echo "  then     as $DEV_USER: bash scripts/pi-setup.sh install, then check (docs/SETUP.md)"
}

# Run by you, only where AllowUsers leaves the dev user out: lets it in from the tailnet.
section_ssh_access() {
    local settings conf=/etc/ssh/sshd_config.d/01-dev-access.conf
    settings="$(sshd -T)"
    # adding AllowUsers where there is none would lock out everyone else, root included
    if ! grep -q '^allowusers ' <<<"$settings"; then
        say "no AllowUsers list, nothing to change"
        return
    fi
    if grep -qE "^allowusers $DEV_USER(@|\$)" <<<"$settings"; then
        say "$DEV_USER is already in AllowUsers"
        return
    fi
    say "allowing $DEV_USER to log in from the tailnet"
    echo "AllowUsers $DEV_USER@100.64.0.0/10 $DEV_USER@fd7a:115c:a1e0::/48" > "$conf"
    sshd -t || { rm -f "$conf"; echo "undone: sshd rejected the change" >&2; exit 1; }
    systemctl reload ssh
    echo "done: now log in as $DEV_USER from a second terminal"
}

# Last on purpose: turns off root and password login. It refuses unless the dev
# user has really logged in with a key, can use sudo, and you confirm that you tested both.
section_harden() {
    local conf=/etc/ssh/sshd_config.d/00-hardening.conf hardening='PasswordAuthentication no
PermitRootLogin no'
    # already done: writing it changed SSH's settings, so the login proof would refuse a rerun
    if [ -f "$conf" ] && [ "$(cat "$conf")" = "$hardening" ]; then
        say "already hardened ($conf); nothing to change"
        return 0
    fi
    [ -s "/home/$DEV_USER/.ssh/authorized_keys" ] || { echo "refusing: $DEV_USER has no SSH key" >&2; exit 1; }
    passwd -S "$DEV_USER" | grep -q " P " || { echo "refusing: $DEV_USER has no password, so sudo would not work; run: passwd $DEV_USER" >&2; exit 1; }
    id -nG "$DEV_USER" | grep -qw sudo || { echo "refusing: $DEV_USER is not in the sudo group" >&2; exit 1; }
    dev_login_proven || {
        echo "refusing: no key login by $DEV_USER since SSH's settings last changed. Log in as $DEV_USER from a" >&2
        echo "second terminal; if it is refused, AllowUsers may be the cause (see the ssh-access section)" >&2
        exit 1
    }
    [ "${CONFIRM_DEV_LOGIN:-}" = "yes" ] || {
        echo "refusing: first log in as $DEV_USER from a second terminal (ssh $DEV_USER@<vps>) and run 'sudo true'," >&2
        echo "then run this section again with CONFIRM_DEV_LOGIN=yes" >&2
        exit 1
    }
    say "turning off root and password login"
    printf '%s\n' "$hardening" > "$conf"
    sshd -t || { rm -f "$conf"; echo "undone: sshd rejected the change" >&2; exit 1; }
    systemctl restart ssh
    echo "done: log in as $DEV_USER from now on"
}

# Run by you after harden (ADR-009): SSH only from your Tailscale devices. It refuses unless Tailscale is
# up, the SSH log shows a key login by the dev user from a tailnet address, and you confirm you can
# open your provider's web console. Opening the tailnet rule first keeps your current session.
section_tailnet_only() {
    has tailscale || { echo "refusing: Tailscale is not installed" >&2; exit 1; }
    tailscale status >/dev/null 2>&1 || { echo "refusing: Tailscale is not connected; run: tailscale up" >&2; exit 1; }
    ip -o link show tailscale0 >/dev/null 2>&1 || { echo "refusing: there is no tailscale0 network interface" >&2; exit 1; }
    dev_login_proven "$TAILNET_FROM" || {
        echo "refusing: no key login by $DEV_USER from a tailnet address since SSH's settings last changed." >&2
        echo "Set HostName in your SSH config to the VPS's Tailscale name or 100.x address, log in as $DEV_USER, run again." >&2
        exit 1
    }
    [ "${CONFIRM_CONSOLE:-}" = "yes" ] || {
        echo "refusing: check that you can open your provider's web console for this server (your way in if" >&2
        echo "Tailscale fails), then run this section again with CONFIRM_CONSOLE=yes" >&2
        exit 1
    }
    say "SSH from the tailnet only"
    ufw allow in on tailscale0 to any port 22 proto tcp comment 'SSH from the tailnet only'
    if grep -qE '^ufw allow OpenSSH( |$)' <<<"$(ufw show added)"; then
        ufw delete allow OpenSSH >/dev/null || { echo "couldn't remove the public OpenSSH rule" >&2; exit 1; }
    fi
    ufw status verbose
    # any other rule that still lets SSH in from anywhere means it isn't done; say which
    local left
    left="$(public_ssh_rules "$(ufw show added)")"
    if [ -n "$left" ]; then
        echo "NOT done: these rules still let SSH in from anywhere; check and remove them with ufw delete:" >&2
        echo "$left" >&2
        exit 1
    fi
    echo "done: SSH answers only on Tailscale. From outside the tailnet, ssh to the public IP now times out."
}

# Sourced (by the tests), the script only defines its functions.
[[ "${BASH_SOURCE[0]}" == "$0" ]] || return 0

need_root
[ $# -ge 1 ] || { sed -n '2,9p' "$0" 2>/dev/null || echo "usage: <section>"; exit 2; }
for section in "$@"; do
    case "$section" in
        base|user|docker|tools|repos|check|harden) "section_$section" ;;
        ssh-access) section_ssh_access ;;
        tailnet-only) section_tailnet_only ;;
        *) echo "unknown section: $section (base user docker tools repos check ssh-access harden tailnet-only)" >&2; exit 2 ;;
    esac
done
