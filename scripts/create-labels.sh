#!/usr/bin/env bash
# Create or update the factory labels in a repository.
# Usage: scripts/create-labels.sh owner/repo
# Requires: gh (authenticated). Reads factory/config/labels.yml (one label per line, flow style).
set -euo pipefail

repo="${1:?usage: $0 owner/repo}"
labels_file="$(dirname "$0")/../factory/config/labels.yml"

count=0
while IFS= read -r line; do
  [[ "$line" =~ name:\ *\"([^\"]+)\" ]] || continue
  name="${BASH_REMATCH[1]}"
  [[ "$line" =~ color:\ *\"([0-9a-fA-F]{6})\" ]] || { echo "no color for $name" >&2; exit 1; }
  color="${BASH_REMATCH[1]}"
  desc=""
  [[ "$line" =~ description:\ *\"([^\"]*)\" ]] && desc="${BASH_REMATCH[1]}"
  gh label create "$name" --repo "$repo" --color "$color" --description "$desc" --force >/dev/null
  echo "ok  $name"
  count=$((count + 1))
done < "$labels_file"

echo "$count labels created/updated in $repo"
