#!/usr/bin/env bash
set -euo pipefail

root="$(cd "$(dirname "$0")/../.." && pwd)"
props="$root/Directory.Build.props"
prefix="$(sed -n 's:.*<VersionPrefix>\(.*\)</VersionPrefix>.*:\1:p' "$props" | head -n 1)"
suffix="$(sed -n 's:.*<VersionSuffix>\(.*\)</VersionSuffix>.*:\1:p' "$props" | head -n 1)"
version="$prefix${suffix:+-$suffix}"

if [ "${1:-}" != "" ]; then
  tag="${1#refs/tags/}"
  if [ "$tag" != "v$version" ]; then
    echo "the tag $tag does not match the version $version in Directory.Build.props" >&2
    exit 1
  fi
  if ! grep -q "^## \[$version\]" "$root/CHANGELOG.md"; then
    echo "CHANGELOG.md has no section for $version" >&2
    exit 1
  fi
fi

echo "$version"
