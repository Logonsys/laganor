#!/bin/sh
set -e

if [ -d /run/systemd/system ]; then
  systemctl daemon-reload > /dev/null 2>&1 || true
fi

case "$1" in
  remove|purge|0)
    echo "Laganor was removed. Its data in /var/lib/laganor and the vault key credential in /etc/credstore.encrypted were kept."
    ;;
esac
