#!/usr/bin/env bash
set -euo pipefail

native() {
  if command -v cygpath > /dev/null 2>&1; then cygpath -m "$1"; else printf '%s\n' "$1"; fi
}

image="${1:-laganor:smoke}"
name="laganor-smoke-$$"
work="$(mktemp -d)"
key="$work/laganor-vault-key"

cleanup() {
  docker rm -f "$name" > /dev/null 2>&1 || true
  docker volume rm -f "$name-data" > /dev/null 2>&1 || true
  rm -rf "$work"
}
trap cleanup EXIT

fail() {
  echo "smoke test failed: $1" >&2
  docker logs "$name" 2>&1 | tail -n 40 >&2 || true
  exit 1
}

wait_healthy() {
  for _ in $(seq 1 60); do
    state="$(docker inspect --format '{{.State.Health.Status}}' "$name" 2>/dev/null || echo missing)"
    if [ "$state" = "healthy" ]; then
      return 0
    fi
    if [ "$(docker inspect --format '{{.State.Running}}' "$name" 2>/dev/null || echo false)" != "true" ]; then
      fail "the container stopped"
    fi
    sleep 2
  done
  fail "the container did not become healthy within 120 seconds"
}

head -c 32 /dev/urandom | base64 > "$key"
chmod 0644 "$key"

docker run -d --name "$name" --label laganor.tests=smoke \
  --read-only --tmpfs /tmp --cap-drop ALL --security-opt no-new-privileges:true \
  -e LAGANOR_VAULT_KEY_FILE=/run/secrets/laganor-vault-key \
  -v "$(native "$key"):/run/secrets/laganor-vault-key:ro" \
  -v "$name-data:/var/lib/laganor" \
  -p 127.0.0.1::8443 \
  "$image" > /dev/null

wait_healthy

port="$(docker port "$name" 8443/tcp | head -n 1 | sed 's/.*://')"
status="$(curl --silent --insecure --write-out '\n%{http_code}' "https://127.0.0.1:$port/healthz" | tail -n 1)"
[ "$status" = "200" ] || fail "GET /healthz from the host answered $status"

[ "$(docker exec "$name" id -u)" = "10001" ] || fail "the service does not run as user 10001"
[ "$(docker exec "$name" id -g)" = "10001" ] || fail "the service does not run as group 10001"

server_version="$(docker exec "$name" laganord --version)"
cli_version="$(docker exec "$name" laganor --version)"
[ -n "$server_version" ] || fail "laganord --version printed nothing"
[ "$server_version" = "$cli_version" ] || fail "laganord ($server_version) and laganor ($cli_version) differ"

docker exec "$name" sh -c 'ls /usr/lib/postgresql/*/bin/pg_dump > /dev/null' || fail "pg_dump is missing"
docker exec "$name" sh -c '! command -v mysqldump && ! command -v mariadb-dump' > /dev/null || fail "a GPL dump tool is bundled"

grep -q "one-time setup token" <<< "$(docker logs "$name" 2>&1)" || fail "the setup token was not announced in the log"
token="$(docker exec "$name" laganor local setup-token 2>/dev/null | tail -n 1 | tr -d '[:space:]')"
[ -n "$token" ] || fail "laganor local setup-token printed nothing"
if grep -qF "$(cat "$key")" <<< "$(docker logs "$name" 2>&1)"; then
  fail "the vault key appears in the log"
fi

mode="$(docker exec "$name" stat -c '%a' /var/lib/laganor/private)"
[ "$mode" = "700" ] || fail "the private directory has mode $mode, expected 700"

docker restart "$name" > /dev/null
wait_healthy
docker logs "$name" 2>&1 | grep -qi "vault" || true

echo "container smoke test passed: $server_version"
