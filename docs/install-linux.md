# Installing Laganor on Linux

Laganor ships as `.deb` and `.rpm` packages for `amd64` (`x86_64`) and `arm64`
(`aarch64`), built with nfpm from `packaging/linux/nfpm.yaml`. They are tested
on Debian 12 and 13, Ubuntu 24.04 and AlmaLinux 9 (an RHEL 9 derivative) and
need systemd. The service and the command-line tool are self-contained: no .NET
runtime is installed or needed.

## Installing

```sh
# Debian, Ubuntu
sudo apt install ./laganor_<version>_amd64.deb

# RHEL, AlmaLinux, Rocky Linux, Fedora
sudo dnf install ./laganor-<version>.x86_64.rpm
```

Verify the download first ([release verification](verifying-releases.md)).
The packages declare the system libraries .NET needs (ICU, OpenSSL, zlib, the
time zone database, CA certificates) and suggest, but do not require, the
PostgreSQL and MariaDB client programs. MySQL and MariaDB dump tools are under
the GPL and are not shipped; install the distribution's `mariadb-client` (or
MySQL's client) for those sources. For PostgreSQL install the client of the
newest major version you back up, for example `postgresql-client-19` from the
PostgreSQL project's repository; Laganor finds it under
`/usr/lib/postgresql/<major>/bin` or `/usr/pgsql-<major>/bin`.

## What the package installs

| Path | Content |
|---|---|
| `/opt/laganor/server`, `/usr/bin/laganord` | the service |
| `/opt/laganor/cli`, `/usr/bin/laganor` | the command-line tool |
| `/usr/lib/systemd/system/laganord.service` | the systemd unit |
| `/usr/lib/sysusers.d/laganor.conf` | the system user `laganor` |
| `/var/lib/laganor` | the data directory, owned by `laganor`, mode `0750` |
| `/usr/share/doc/laganor` | licence and notice |

On a fresh install, and when `systemd-creds` is available (systemd 250 or
later), the package creates the vault key as an encrypted systemd credential in
`/etc/credstore.encrypted/laganor-vault-key` and a drop-in
`/etc/systemd/system/laganord.service.d/vault-key.conf` that loads it with
`LoadCredentialEncrypted=`. The vault then opens only on this host (protector
`systemd`, [secret-vault.md](secret-vault.md), section 4.4). On older systemd,
or when a vault already exists, nothing is created and the vault uses the
`keyfile` protector unless you configure another; see the trust model in that
document before relying on it. Back up the credential file together with the
host's credential key, or confirm the key escrow, before you rely on the
installation.

## Starting

The package does not start the service on its own:

```sh
sudo systemctl enable --now laganord
journalctl -u laganord        # shows the one-time setup token
sudo -u laganor laganor local setup-token
```

Laganor listens on `localhost:8443` until you change the network settings in
the console or in `/var/lib/laganor/laganor.json` ([network-and-tls.md](network-and-tls.md)).

## The service sandbox

The unit runs as `laganor` without capabilities, with `ProtectSystem=strict`,
`ProtectHome=yes`, private `/tmp` and devices, and the usual kernel and
namespace restrictions. Only `/var/lib/laganor` is writable. A staging folder
outside the data directory, a key file elsewhere or a mounted share must be
made writable with a drop-in:

```sh
sudo systemctl edit laganord
```

```ini
[Service]
ReadWritePaths=/srv/laganor-staging
```

## Upgrading and removing

Installing a newer package replaces the programs and restarts a running
service; database migrations run at start-up after a safety copy. Removing the
package stops and disables the service and keeps `/var/lib/laganor` and the
vault key credential; delete them by hand only when the backups and the catalog
are no longer needed.

## Install test

`packaging/linux/build-packages.sh <version> [amd64] [arm64]` publishes both
programs self-contained and builds both packages into `artifacts/packages`.
`packaging/linux/install-test.sh artifacts/packages [image...]` installs the
package in clean Debian 12, Debian 13, Ubuntu 24.04 and AlmaLinux 9 containers
and checks the user, the data directory permissions, the unit, that both
programs report the same version, that the service starts and answers
`/healthz`, that the setup token is announced, that the private directory is
`0700`, that the vault key never appears in the output, and that removing the
package keeps the data. CI runs it on every change.
