#!/usr/bin/env bash
set -euo pipefail

native() {
  if command -v cygpath > /dev/null 2>&1; then cygpath -m "$1"; else printf '%s\n' "$1"; fi
}

packages="${1:?usage: systemd-test.sh <packages directory> [container|host]}"
mode="${2:-container}"
deb="$(ls "$packages"/laganor_*_amd64.deb | head -n 1)"
image="laganor-systemd-test"
name="laganor-systemd-$$"

run() {
  if [ "$mode" = container ]; then
    docker exec -e DEBIAN_FRONTEND=noninteractive "$name" sh -c "$1"
  else
    sudo DEBIAN_FRONTEND=noninteractive sh -c "$1"
  fi
}

cleanup() {
  if [ "$mode" = container ] && [ -z "${KEEP:-}" ]; then
    docker rm -f "$name" > /dev/null 2>&1 || true
  fi
}
trap cleanup EXIT

fail() {
  echo "systemd test failed: $1" >&2
  run 'journalctl -u laganord --no-pager -n 60' >&2 || true
  exit 1
}

healthy() {
  for _ in $(seq 1 60); do
    if run 'curl --silent --insecure --fail --output /dev/null https://127.0.0.1:8443/healthz'; then
      return 0
    fi
    sleep 2
  done
  return 1
}

if [ "$mode" = container ]; then
  docker build -q -t "$image" - > /dev/null <<'DOCKERFILE'
FROM debian:13
RUN apt-get update \
 && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends systemd systemd-sysv curl ca-certificates \
 && rm -rf /var/lib/apt/lists/*
CMD ["/lib/systemd/systemd"]
DOCKERFILE
  docker run -d --name "$name" --label laganor.tests=systemd --privileged --cgroupns=host \
    -v /sys/fs/cgroup:/sys/fs/cgroup:rw --tmpfs /run --tmpfs /run/lock "$image" > /dev/null
  for _ in $(seq 1 30); do
    state="$(run 'systemctl is-system-running 2> /dev/null' || true)"
    case "$state" in running|degraded) break ;; esac
    sleep 1
  done
  docker cp "$(native "$deb")" "$name:/root/laganor.deb"
else
  sudo cp "$deb" /root/laganor.deb
fi

run 'apt-get update -qq && apt-get install -y -qq /root/laganor.deb' > /dev/null || fail "apt could not install the package"

run 'test -s /etc/credstore.encrypted/laganor-vault-key' || fail "the encrypted vault key credential was not created"
run 'grep -q "LoadCredentialEncrypted=laganor-vault-key" /etc/systemd/system/laganord.service.d/vault-key.conf' || fail "the vault key drop-in was not created"
run 'systemd-analyze verify /usr/lib/systemd/system/laganord.service' || fail "systemd-analyze rejects the unit"
if run 'systemctl is-active --quiet laganord'; then
  fail "the service started without being asked to"
fi

credentials=1
run 'printf "[Service]\nType=oneshot\nLoadCredentialEncrypted=laganor-vault-key:/etc/credstore.encrypted/laganor-vault-key\nExecStart=/bin/sh -c \"test -s \$\$CREDENTIALS_DIRECTORY/laganor-vault-key\"\n" > /etc/systemd/system/laganor-credential-probe.service && systemctl daemon-reload && systemctl start laganor-credential-probe' > /dev/null 2>&1 || credentials=0
run 'rm -f /etc/systemd/system/laganor-credential-probe.service && systemctl daemon-reload' > /dev/null 2>&1 || true

run 'systemctl enable --now laganord' > /dev/null 2>&1
healthy || fail "the service did not answer /healthz within 120 seconds"

[ "$(run 'systemctl show -p Type --value laganord')" = "notify" ] || fail "the unit is not Type=notify"
user="$(run 'stat -c %U /proc/$(systemctl show -p MainPID --value laganord)')"
[ "$user" = "laganor" ] || fail "the service runs as $user"
grep -q "setup token" <<< "$(run 'journalctl -u laganord --no-pager')" || fail "the setup token is not mentioned in the journal"
run 'test -e /var/lib/laganor/private/secrets.vault' || fail "the vault was not created"
if [ "$credentials" = 1 ]; then
  run 'test ! -e /var/lib/laganor/private/vault.key' || fail "the keyfile protector was used instead of the systemd credential"
  grep -q '"systemd" protector' <<< "$(run 'journalctl -u laganord --no-pager')" || fail "the vault was not opened with the systemd protector"
else
  echo "note: this systemd cannot pass credentials to services (systemd in a container); the vault key protector was not checked"
fi

run 'systemctl restart laganord'
healthy || fail "the service did not come back after a restart"

run 'apt-get remove -y -qq laganor' > /dev/null || fail "the package could not be removed"
if run 'systemctl is-active --quiet laganord'; then
  fail "the service still runs after removal"
fi
run 'test -e /var/lib/laganor/private/secrets.vault' || fail "removal deleted the vault"

echo "systemd test passed ($mode)"
