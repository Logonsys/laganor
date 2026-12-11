#!/bin/sh
set -eu

fail() {
  echo "install test failed: $1" >&2
  [ -f /tmp/laganord.log ] && tail -n 40 /tmp/laganord.log >&2
  exit 1
}

if command -v apt-get > /dev/null 2>&1; then
  export DEBIAN_FRONTEND=noninteractive
  apt-get update -qq
  apt-get install -y -qq curl /packages/laganor_*_amd64.deb > /tmp/install.log 2>&1 || { cat /tmp/install.log >&2; fail "apt could not install the package"; }
  remove="apt-get remove -y -qq laganor"
else
  dnf install -y -q /packages/laganor-*.x86_64.rpm > /tmp/install.log 2>&1 || { cat /tmp/install.log >&2; fail "dnf could not install the package"; }
  remove="dnf remove -y -q laganor"
fi

getent passwd laganor > /dev/null || fail "the laganor user was not created"
[ "$(stat -c '%U:%G %a' /var/lib/laganor)" = "laganor:laganor 750" ] || fail "/var/lib/laganor has $(stat -c '%U:%G %a' /var/lib/laganor)"
[ -f /usr/lib/systemd/system/laganord.service ] || fail "the systemd unit is missing"
[ -f /usr/lib/sysusers.d/laganor.conf ] || fail "the sysusers file is missing"

server="$(laganord --version)" || fail "laganord --version failed"
cli="$(laganor --version)" || fail "laganor --version failed"
[ "$server" = "$cli" ] || fail "laganord ($server) and laganor ($cli) differ"

key="$(head -c 32 /dev/urandom | base64)"
runuser -u laganor -- env LAGANOR_HOME=/var/lib/laganor LAGANOR_VAULT_KEY="$key" laganord > /tmp/laganord.log 2>&1 &
pid=$!
ready=0
for _ in $(seq 1 60); do
  if curl --silent --insecure --fail --output /dev/null https://127.0.0.1:8443/healthz; then
    ready=1
    break
  fi
  kill -0 "$pid" 2> /dev/null || fail "laganord exited"
  sleep 2
done
[ "$ready" = 1 ] || fail "laganord did not answer /healthz within 120 seconds"
grep -q "one-time setup token" /tmp/laganord.log || fail "the setup token was not announced"
[ "$(stat -c '%a' /var/lib/laganor/private)" = "700" ] || fail "the private directory is not 0700"
if grep -qF "$key" /tmp/laganord.log; then
  fail "the vault key appears in the log"
fi
kill "$pid"
wait "$pid" 2> /dev/null || true

$remove > /tmp/remove.log 2>&1 || { cat /tmp/remove.log >&2; fail "the package could not be removed"; }
[ ! -e /usr/bin/laganord ] || fail "laganord is still installed after removal"
[ -d /var/lib/laganor/private ] || fail "removing the package deleted the data directory"

echo "ok: $server"
