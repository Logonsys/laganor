#!/usr/bin/env bash
set -euo pipefail

out="${1:?usage: feed-key.sh <file for the new key>}"
if [ -e "$out" ]; then
  echo "$out exists; choose a new file" >&2
  exit 1
fi

umask 077
openssl genpkey -algorithm EC -pkeyopt ec_paramgen_curve:P-256 -out "$out"
echo "The key is in $out. Its public key, for src/Laganor.Core/Updates/ReleaseKeys.cs:"
openssl pkey -in "$out" -pubout
