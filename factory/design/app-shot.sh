#!/bin/sh
# The developer's camera (ADR-173): sh ~/app-shots/app-shot.sh before|after <screen-name> <http://localhost:PORT/path>
# Run it in the ticket's worktree. The pictures go beside it, never into it, so no commit holds them.
set -eu
case "${1:-}" in before | after) ;; *) echo "usage: app-shot.sh before|after <screen-name> <http://localhost:PORT/path>" >&2; exit 2 ;; esac
[ "$#" -eq 3 ] || { echo "usage: app-shot.sh before|after <screen-name> <http://localhost:PORT/path>" >&2; exit 2; }
tools=$(cd -- "$(dirname -- "$0")" && pwd)
out="$(git rev-parse --show-toplevel).screens/$1"
mkdir -p -- "$out"
# the host's network, because the app under test listens on the sandbox's localhost
exec timeout 120 docker run --rm --network host --user "$(id -u):$(id -g)" -e HOME=/tmp \
  -v "$tools:/tools:ro" -v "$out:/out" -w /tmp "$(cat "$tools/image")" node /tools/app-shot.mjs "$3" "$2" /out
