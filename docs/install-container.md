# Running Laganor in a container

The image `ghcr.io/logonsys/laganor`, also published as `logonsys/laganor` on
Docker Hub, runs `laganord` for `linux/amd64` and `linux/arm64`. It is built from `packaging/container/Dockerfile` on the
official .NET ASP.NET runtime image (Debian) and contains:

| Path | Content |
|---|---|
| `/opt/laganor/server` | `laganord`, the service, with the web console built in |
| `/opt/laganor/cli` | `laganor`, the command-line tool |
| `/usr/lib/postgresql/19/bin` | the PostgreSQL 19 client programs (`pg_dump`, `pg_dumpall`, `pg_restore`, `psql`, `pg_basebackup`, `pg_receivewal`) from the PostgreSQL project's Debian repository; they read every server from PostgreSQL 13 on |
| `/var/lib/laganor` | the data directory (`LAGANOR_HOME`), a volume |

The service runs as user and group `10001` (`laganor`), never as root, listens
on `0.0.0.0:8443` with a self-signed certificate (see
[network-and-tls.md](network-and-tls.md)) and needs no capabilities. The image
contains no MySQL or MariaDB client: `mysqldump` and `mariadb-dump` are under the
GPL and Laganor does not ship them. To back up MySQL or MariaDB from the
container, build your own image on top of it:

```dockerfile
FROM ghcr.io/logonsys/laganor:1
USER root
RUN apt-get update && apt-get install -y --no-install-recommends mariadb-client && rm -rf /var/lib/apt/lists/*
USER 10001:10001
```

## Starting it

The vault key must not live next to the vault (see
[secret-vault.md](secret-vault.md)). In a container it comes from a file the
orchestrator mounts, through `LAGANOR_VAULT_KEY_FILE` (protector `env`). Create
it once, keep a copy outside the host, and never put it in the volume. On Linux
the container's user (10001) must own it; Docker Desktop needs no owner change.
The scripts `https://laganor.com/install.sh` and `install.ps1` do all of this:

```sh
openssl rand -base64 32 > laganor-vault-key
chmod 0400 laganor-vault-key
sudo chown 10001:10001 laganor-vault-key
```

With Docker Compose, `packaging/container/compose.yaml` mounts that file as a
secret, keeps the data in the named volume `laganor-data`, makes the root file
system read-only, drops every capability and forbids privilege escalation:

```sh
docker compose -f packaging/container/compose.yaml up -d
docker compose -f packaging/container/compose.yaml logs laganor
```

The host port is `LAGANOR_PORT` from a `.env` file next to `compose.yaml`,
8443 when it is not set. The install scripts check the port first; when it is
in use they offer the next free port, or take it themselves when no terminal is
attached, and write the choice to `.env`. They replace `compose.yaml` on every
run and keep the previous one as `compose.yaml.bak`; local changes belong in
`compose.override.yaml`, which they do not touch.

The first start prints a one-time setup token. Open `https://<host>:8443`,
accept the self-signed certificate after comparing its fingerprint with the log,
and complete the setup with the token. The token can be shown again with:

```sh
docker compose -f packaging/container/compose.yaml exec laganor laganor local setup-token
```

Without Compose:

```sh
docker run -d --name laganor --restart unless-stopped \
  --read-only --tmpfs /tmp --cap-drop ALL --security-opt no-new-privileges:true \
  -e LAGANOR_VAULT_KEY_FILE=/run/secrets/laganor-vault-key \
  -v "$PWD/laganor-vault-key:/run/secrets/laganor-vault-key:ro" \
  -v laganor-data:/var/lib/laganor \
  -p 8443:8443 \
  ghcr.io/logonsys/laganor:1
```

## Settings

Every bootstrap setting can be given as an environment variable
`LAGANOR_<Section>__<Key>` ([configuration.md](configuration.md)). The image sets:

| Variable | Value | Meaning |
|---|---|---|
| `LAGANOR_HOME` | `/var/lib/laganor` | data directory |
| `LAGANOR_SERVER__LISTEN__0` | `0.0.0.0:8443` | listen on every interface of the container |
| `LAGANOR_HEALTH_URL` | `https://127.0.0.1:8443/healthz` | address the health check calls |

If you change the listen address, the TLS mode or the port, change
`LAGANOR_HEALTH_URL` to match, or the container is reported unhealthy. Behind a
reverse proxy, use `LAGANOR_SERVER__TLS__MODE=none` with the proxy settings
described in [network-and-tls.md](network-and-tls.md).

## Health

The image's health check calls `/healthz` every 30 seconds with `curl`, after a
start period of 60 seconds. `docker inspect --format '{{.State.Health.Status}}'`
shows the result. `laganord --version` and `laganor --version` print the version.

## Staging and backups that the database server writes

SQL Server writes its backup files itself, into a staging folder both sides can
reach ([data-directory.md](data-directory.md)). In a container that folder is a
bind mount or a network share mounted into the container at the path set as the
source's staging folder, and the database server writes to the same share under
its own path (the source's server-side staging folder). PostgreSQL, MySQL and
MariaDB stream their backups to Laganor and need no shared folder. A SQL Server
source with direct write to storage ([storage.md](storage.md), section 2.2) needs
no shared folder for backups or for restores from that target.

For SQL Server on a Windows machine, share a folder on that machine and mount it into the container in `compose.override.yaml` next to `compose.yaml` (the install script never changes that file). On the SQL Server machine, as an administrator (`<account>` is the account the share is mounted with):

```powershell
New-Item -ItemType Directory -Force C:\LaganorStaging\erp | Out-Null
New-SmbShare -Name laganor-staging -Path C:\LaganorStaging -ChangeAccess '<DOMAIN>\<account>'
icacls C:\LaganorStaging /grant 'NT Service\MSSQLSERVER:(OI)(CI)M' '<DOMAIN>\<account>:(OI)(CI)M'
```

In `compose.override.yaml`, with the IP address of the SQL Server machine and `LAGANOR_SMB_PASSWORD` in `.env`:

```yaml
services:
  laganor:
    volumes:
      - laganor-staging:/mnt/laganor-staging
volumes:
  laganor-staging:
    driver: local
    driver_opts:
      type: cifs
      device: //192.0.2.10/laganor-staging
      o: addr=192.0.2.10,username=<account>,password=${LAGANOR_SMB_PASSWORD},domain=<DOMAIN>,uid=10001,gid=10001,file_mode=0660,dir_mode=0770,vers=3.0
```

The source then uses `/mnt/laganor-staging/<source>` as Laganor's path and `C:\LaganorStaging\<source>` as the server's path. When the container cannot write to the staging folder, the check names this mount as the fix (`core.staging-not-writable.container.fix`).

Point-in-time restores of PostgreSQL whole-server backups start a temporary
PostgreSQL of the same major version. The image does not contain PostgreSQL
server programs or a container runtime; mount the server programs of the needed
major version and set them on the source, or run those restores from a Laganor
installed on a host ([engine-postgresql.md](engine-postgresql.md)).

## Upgrades and backups of Laganor itself

The volume holds the database, the vault, the keys and the logs. Pull the new
image and recreate the container; database migrations run at start-up after a
safety copy ([configuration.md](configuration.md)). Back up the volume and the
vault key file separately. The escrow of the backup encryption keys
([encryption-format.md](encryption-format.md)) is what lets you read backups if
both are lost.

## Smoke test

`packaging/container/smoke-test.sh <image>` starts the image read-only without
capabilities, waits until it is healthy, and checks that `/healthz` answers from
the host, that the service runs as `10001:10001`, that `laganord` and `laganor`
report the same version, that `pg_dump` is present and no GPL dump tool is,
that the setup token is announced and can be shown again, that the vault key
never appears in the log, that the private directory has mode `0700`, and that
the container is healthy again after a restart. CI runs it on every change.
