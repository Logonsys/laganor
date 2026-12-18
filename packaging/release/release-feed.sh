#!/usr/bin/env bash
set -euo pipefail

version="${1:?usage: release-feed.sh <version> <folder>}"
folder="${2:?usage: release-feed.sh <version> <folder>}"
root="$(cd "$(dirname "$0")/../.." && pwd)"
repository="${GITHUB_REPOSITORY:-logonsys/laganor}"
repository="$(printf '%s' "$repository" | tr '[:upper:]' '[:lower:]')"

if [ -z "${RELEASE_FEED_KEY:-}" ]; then
  echo "RELEASE_FEED_KEY is not set: the release announcement cannot be signed (see packaging/release/feed-key.sh)" >&2
  exit 1
fi

key_file="$(mktemp)"
trap 'rm -f "$key_file"' EXIT
chmod 600 "$key_file"
printf '%s\n' "$RELEASE_FEED_KEY" > "$key_file"

public_key="$(openssl pkey -in "$key_file" -pubout)"
trusted=true
while IFS= read -r line; do
  grep -qF -- "$line" "$root/src/Laganor.Core/Updates/ReleaseKeys.cs" || trusted=false
done < <(printf '%s\n' "$public_key" | grep -v -- '-----')
if [ "$trusted" != true ]; then
  echo "the public half of RELEASE_FEED_KEY is not in src/Laganor.Core/Updates/ReleaseKeys.cs; installed versions could not check the announcement" >&2
  exit 1
fi

section="$(awk -v v="$version" '$0 ~ "^## \\[" { if (found) exit; if (index($0, "## [" v "]") == 1) found = 1 } found' "$root/CHANGELOG.md")"
security=false
if printf '%s\n' "$section" | grep -q '^### Security'; then
  security=true
fi

files='[]'
for path in "$folder"/*.msi "$folder"/*.deb "$folder"/*.rpm; do
  [ -e "$path" ] || continue
  name="$(basename "$path")"
  sha256="$(sha256sum -- "$path" | cut -d ' ' -f 1)"
  files="$(jq -c --arg name "$name" --arg sha256 "$sha256" \
    --arg url "https://github.com/$repository/releases/download/v$version/$name" \
    '. + [{name: $name, sha256: $sha256, url: $url}]' <<<"$files")"
done

jq -n --arg version "$version" --arg published "$(date -u +%Y-%m-%dT%H:%M:%SZ)" --argjson security "$security" \
  --arg notes "https://github.com/$repository/releases/tag/v$version" --argjson files "$files" \
  '{schema: 1, product: "laganor", version: $version, published: $published, security: $security, notes: $notes, files: $files}' \
  > "$folder/release.json"

openssl dgst -sha256 -sign "$key_file" -out "$folder/release.json.sig" "$folder/release.json"
openssl dgst -sha256 -verify <(printf '%s\n' "$public_key") -signature "$folder/release.json.sig" "$folder/release.json" >/dev/null
cat "$folder/release.json"
