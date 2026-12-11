#!/usr/bin/env bash
set -euo pipefail

native() {
  if command -v cygpath > /dev/null 2>&1; then cygpath -m "$1"; else printf '%s\n' "$1"; fi
}

packages="${1:?usage: install-test.sh <packages directory> [image...]}"
shift
images=("$@")
if [ "${#images[@]}" -eq 0 ]; then
  images=(debian:12 debian:13 ubuntu:24.04 almalinux:9)
fi

packages="$(native "$(cd "$packages" && pwd)")"
script="$(native "$(cd "$(dirname "$0")" && pwd)")/install-test-inside.sh"

for image in "${images[@]}"; do
  echo "== $image"
  docker run --rm --label laganor.tests=packages \
    -v "$packages:/packages:ro" -v "$script:/install-test-inside.sh:ro" \
    "$image" sh /install-test-inside.sh
done

echo "package install tests passed on: ${images[*]}"
