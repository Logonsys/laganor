#!/usr/bin/env bash
set -euo pipefail

version="${1:?usage: release-notes.sh <version>}"
root="$(cd "$(dirname "$0")/../.." && pwd)"
awk -v heading="## [$version]" '
  index($0, heading) == 1 { printing = 1; next }
  printing && /^## \[/ { exit }
  printing { print }
' "$root/CHANGELOG.md" | sed -e '/./,$!d'
