#!/bin/sh
set -e

if command -v systemd-sysusers > /dev/null 2>&1; then
  systemd-sysusers /usr/lib/sysusers.d/laganor.conf
elif ! getent passwd laganor > /dev/null 2>&1; then
  useradd --system --user-group --home-dir /var/lib/laganor --no-create-home --shell /usr/sbin/nologin laganor
fi

install -d -o laganor -g laganor -m 0750 /var/lib/laganor

credential=/etc/credstore.encrypted/laganor-vault-key
dropin=/etc/systemd/system/laganord.service.d/vault-key.conf
if [ ! -e "$dropin" ] && [ ! -e /var/lib/laganor/private/secrets.vault ] && command -v systemd-creds > /dev/null 2>&1; then
  install -d -m 0700 /etc/credstore.encrypted
  if [ ! -e "$credential" ]; then
    head -c 32 /dev/urandom | base64 | systemd-creds encrypt --name=laganor-vault-key - "$credential"
    chmod 0600 "$credential"
  fi
  install -d -m 0755 /etc/systemd/system/laganord.service.d
  printf '[Service]\nLoadCredentialEncrypted=laganor-vault-key:%s\n' "$credential" > "$dropin"
fi

if [ -d /run/systemd/system ]; then
  systemctl daemon-reload > /dev/null 2>&1 || true
  if systemctl is-active --quiet laganord; then
    systemctl try-restart laganord > /dev/null 2>&1 || true
  fi
fi

if [ ! -e /var/lib/laganor/private/laganor.db ]; then
  echo "Laganor is installed. Start it with: systemctl enable --now laganord"
  echo "The one-time setup token is then shown by: journalctl -u laganord"
  echo "or by: sudo -u laganor laganor local setup-token"
fi
