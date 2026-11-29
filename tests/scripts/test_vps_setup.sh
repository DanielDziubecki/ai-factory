#!/usr/bin/env bash
# Sourced by run.sh. Each test runs in a subshell that sources scripts/vps-setup.sh.
# shellcheck disable=SC2329,SC2016  # t_* run by name through check/refuses; single-quoted code runs in bash -c

vs() { (
    # shellcheck source=/dev/null
    source "$ROOT/scripts/vps-setup.sh"
    "$@"
); }

# `ufw show added` output, as it looks on the VPS before and after tailnet-only
BEFORE="ufw allow OpenSSH"
AFTER="ufw allow in on tailscale0 to any port 22 proto tcp comment 'SSH from the tailnet only'
ufw allow in on incusbr0 to any port 53 comment 'Incus sandbox: DNS'"
EXTRA="$AFTER
ufw allow 22/tcp"

# Codex review: rerunning base after tailnet-only added public SSH again
check "base sees the tailnet-only SSH rule, so it adds no public one" vs ssh_rule_present "$AFTER"
check "base sees an existing OpenSSH rule" vs ssh_rule_present "$BEFORE"
refuses "base adds SSH when there is no rule for it" vs ssh_rule_present "ufw allow in on incusbr0 to any port 53"

# Codex review: tailnet-only removed only the OpenSSH rule and said done
t_public_after() { [ -z "$(vs public_ssh_rules "$AFTER")" ]; }
check "after tailnet-only, no public SSH rule is left" t_public_after
t_public_extra() { [ "$(vs public_ssh_rules "$EXTRA")" = "ufw allow 22/tcp" ]; }
check "another public SSH rule (22/tcp) is found" t_public_extra
t_public_before() { [ "$(vs public_ssh_rules "$BEFORE")" = "ufw allow OpenSSH" ]; }
check "the public OpenSSH rule is found" t_public_before

# Codex review: DEV_USER and FACTORY_REPO went into shell code and regexes unchecked
refuses "a DEV_USER with shell syntax is refused" env DEV_USER='dev;id' bash -c 'source "$1"' _ "$ROOT/scripts/vps-setup.sh"
refuses "a DEV_USER with regex characters is refused" env DEV_USER='d.v' bash -c 'source "$1"' _ "$ROOT/scripts/vps-setup.sh"
refuses "a FACTORY_REPO with shell syntax is refused" env FACTORY_REPO='a/b;id' bash -c 'source "$1"' _ "$ROOT/scripts/vps-setup.sh"
check "the default DEV_USER and FACTORY_REPO are accepted" bash -c 'source "$1"' _ "$ROOT/scripts/vps-setup.sh"
