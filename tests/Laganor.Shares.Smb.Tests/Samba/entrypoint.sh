#!/bin/sh
set -eu
adduser -D -H -s /sbin/nologin "$SMB_USER"
printf '%s\n%s\n' "$SMB_PASSWORD" "$SMB_PASSWORD" | smbpasswd -a -s "$SMB_USER" >/dev/null
mkdir -p /share /share/readonly
if [ -z "${SMB_FORCE_USER:-}" ]; then
  chown "$SMB_USER" /share
  FORCE=""
else
  FORCE="force user = ${SMB_FORCE_USER}
  create mask = 0777
  force create mode = 0666
  directory mask = 0777
  force directory mode = 0777"
fi
cat > /etc/samba/smb.conf <<CONF
[global]
  server role = standalone server
  map to guest = never
  disable netbios = yes
  smb ports = 445
  load printers = no
  printing = bsd
  printcap name = /dev/null
  disable spoolss = yes
  server min protocol = ${SMB_MIN_PROTOCOL:-SMB2_02}
  server max protocol = ${SMB_MAX_PROTOCOL:-SMB3_11}
  server signing = ${SMB_SIGNING:-default}
  server smb encrypt = ${SMB_ENCRYPT:-if_required}
  log level = 1

[staging]
  path = /share
  read only = no
  valid users = $SMB_USER
  $FORCE

[readonly]
  path = /share/readonly
  read only = yes
  valid users = $SMB_USER
CONF
exec smbd --foreground --no-process-group --debug-stdout
