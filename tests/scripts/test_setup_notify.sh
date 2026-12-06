#!/usr/bin/env bash
# Sourced by run.sh. Tests scripts/setup-notify.sh without network, cron or real keys.
# shellcheck disable=SC2329  # t_* run by name through check/refuses

sn() { (
    # shellcheck source=/dev/null
    source "$ROOT/scripts/setup-notify.sh"
    "$@"
); }

t_topic() { local t; t="$(sn make_topic)"; sn valid_topic "$t" && [ "${#t}" -eq 32 ] && [ "$t" != "$(sn make_topic)" ]; }
check "a new topic is random, 32 characters and valid" t_topic
refuses "a short topic is refused" sn valid_topic factory-abc
refuses "a topic with a slash is refused" sn valid_topic 'factory-aaaaaaaaaaaa/../x'
check "a Langfuse public key is recognised" sn valid_public_key pk-lf-1234abcd-ef56
refuses "a secret key is not a public key" sn valid_public_key sk-lf-1234abcd-ef56
refuses "a key with a quote is refused (it goes into curl's config)" sn valid_secret_key 'sk-lf-1234abcd"x'
refuses "an http host is refused" sn valid_host http://cloud.langfuse.com
check "19:07 is a time" sn valid_time 19:07
refuses "24:00 is not a time" sn valid_time 24:00

t_private() {
    local f="$TMP/cfg/secret.env"
    printf 'A=1\n' | sn write_private "$f"
    [ "$(sn file_mode "$f")" = "600" ]
}
check "secret files are written with mode 600" t_private

t_ensure() {
    local f="$TMP/loose.env"; printf 'A=1\n' > "$f"; chmod 644 "$f"
    sn ensure_private "$f" 2>/dev/null
    [ "$(sn file_mode "$f")" = "600" ]
}
check "a loose secret file is tightened to 600" t_ensure

t_env() {
    printf '# c\nNTFY_TOPIC="factory-0123456789abcdef01234567"\nOTHER=x\n' > "$TMP/n.env"
    [ "$(sn env_value "$TMP/n.env" NTFY_TOPIC)" = "factory-0123456789abcdef01234567" ] &&
        [ -z "$(sn env_value "$TMP/n.env" MISSING)" ] && [ -z "$(sn env_value "$TMP/none.env" X)" ]
}
check "env values are read with or without quotes" t_env

t_cron_line() {
    local l; l="$(sn cron_line 09:05)"
    [[ "$l" == "5 9 * * * cd "* ]] && [[ "$l" == *"summary --notify"* ]] && [[ "$l" == *"# factory summary --notify" ]]
}
check "the cron line runs at the given time (no leading zeros)" t_cron_line

# a fake crontab that keeps the table in a file
t_cron_once() {
    local bin="$TMP/bin"; mkdir -p "$bin"
    cat > "$bin/crontab" <<SH
#!/usr/bin/env bash
if [ "\$1" = "-l" ]; then [ -f "$TMP/crontab.txt" ] && cat "$TMP/crontab.txt" || exit 1; else cat > "$TMP/crontab.txt"; fi
SH
    chmod +x "$bin/crontab"; rm -f "$TMP/crontab.txt"
    echo "0 1 * * * existing-job" > "$TMP/crontab.txt"
    PATH="$bin:$PATH" sn add_cron "$(sn cron_line 19:07)"
    PATH="$bin:$PATH" sn has_cron || return 1
    grep -q existing-job "$TMP/crontab.txt" && [ "$(wc -l < "$TMP/crontab.txt")" -eq 2 ]
}
check "the cron line is added and other jobs are kept" t_cron_once
