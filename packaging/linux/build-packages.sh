#!/usr/bin/env bash
set -euo pipefail

native() {
  if command -v cygpath > /dev/null 2>&1; then cygpath -m "$1"; else printf '%s\n' "$1"; fi
}

version="${1:?usage: build-packages.sh <version> [arch...]}"
shift
architectures=("$@")
if [ "${#architectures[@]}" -eq 0 ]; then
  architectures=(amd64 arm64)
fi

root="$(native "$(cd "$(dirname "$0")/../.." && pwd)")"
out="$root/artifacts/packages"
mkdir -p "$out"
nfpm_image="${NFPM_IMAGE:-goreleaser/nfpm:v2.44.0}"

prefix="${version%%-*}"
suffix=""
if [ "$prefix" != "$version" ]; then
  suffix="${version#*-}"
fi

for arch in "${architectures[@]}"; do
  case "$arch" in
    amd64) rid=linux-x64 ;;
    arm64) rid=linux-arm64 ;;
    *) echo "unsupported architecture: $arch" >&2; exit 2 ;;
  esac
  publish="artifacts/publish/current"
  rm -rf "$root/$publish"
  dotnet publish "$root/src/Laganor.Server/Laganor.Server.csproj" -c Release -r "$rid" --self-contained true \
    -p:VersionPrefix="$prefix" -p:VersionSuffix="$suffix" -o "$root/$publish/server"
  dotnet publish "$root/src/Laganor.Cli/Laganor.Cli.csproj" -c Release -r "$rid" --self-contained true \
    -p:VersionPrefix="$prefix" -p:VersionSuffix="$suffix" -o "$root/$publish/cli"
  find "$root/$publish" -name '*.pdb' -delete
  for packager in deb rpm; do
    docker run --rm -v "$root:/work" -w /work \
      -e LAGANOR_ARCH="$arch" -e LAGANOR_VERSION="$version" \
      -e NFPM_SIGNING_KEY_FILE -e NFPM_PASSPHRASE \
      "$nfpm_image" package --config packaging/linux/nfpm.yaml --packager "$packager" --target artifacts/packages/
  done
done

ls -l "$out"
