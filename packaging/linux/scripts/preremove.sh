#!/bin/sh
set -e

remove=0
case "$1" in
  remove|purge|0) remove=1 ;;
esac

if [ "$remove" = 1 ] && [ -d /run/systemd/system ]; then
  systemctl disable --now laganord > /dev/null 2>&1 || true
fi
