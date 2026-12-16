<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/brand/laganor-logo-dark.svg">
  <img src="docs/brand/laganor-logo.svg" alt="Laganor logo" width="112">
</picture>

# Laganor

Backup and restore for PostgreSQL, SQL Server, MySQL and MariaDB. Backups are encrypted on your server, stored where you choose and test-restored on a schedule.

[Website](https://laganor.com) | [Documentation](https://laganor.com/docs/) | [Download](https://github.com/logonsys/laganor/releases/latest)

![The Laganor console showing a SQL Server source](docs/images/console.png)

## Features

- Full, differential and log backups, and restores to a point in time.
- AES-256-GCM encryption on your server, with an escrow copy of the key that opens every backup without Laganor.
- Storage on folders and shares, S3-compatible services with Object Lock, Azure Blob with immutability, SFTP and Google Drive.
- Checks before every restore: data loss, space, key, permissions and expected duration.
- Restore drills that restore the newest backups into a temporary database, check it and remove it.
- Web console in English and Turkish, REST API, command-line tool, single sign-on, roles and an append-only audit log.
- Runs on Windows, Linux and in containers.

| Database | Full | Differential | Log | Point in time |
|---|---|---|---|---|
| PostgreSQL | Database or server | No | WAL | Yes |
| SQL Server | Yes | Yes | Transaction log | Yes |
| MySQL | Yes | No | Binary log | Yes |
| MariaDB | Yes | No | Binary log | Yes |

## Install

| Platform | Command | Guide |
|---|---|---|
| Container | `docker compose up -d` | [Container](https://laganor.com/docs/install-container/) |
| Debian, Ubuntu | `sudo apt install ./laganor_*_amd64.deb` | [Linux](https://laganor.com/docs/install-linux/) |
| RHEL, AlmaLinux, Rocky, Fedora | `sudo dnf install ./laganor-*.x86_64.rpm` | [Linux](https://laganor.com/docs/install-linux/) |
| Windows | `msiexec /i laganor-<version>-win-x64.msi` | [Windows](https://laganor.com/docs/install-windows/) |

Images: `ghcr.io/logonsys/laganor` and `logonsys/laganor` on Docker Hub. Every release is signed with Sigstore; see [Verify a release](https://laganor.com/docs/verify-release/).

## Documentation

User documentation is at [laganor.com/docs](https://laganor.com/docs/). This repository holds the specifications:

| Document | Content |
|---|---|
| [Encryption format](docs/encryption-format.md) | Backup file format, key escrow, test vectors, offline decryption |
| [Backup manifest](docs/manifest-format.md) | The encrypted manifest stored with every copy |
| [Secret vault](docs/secret-vault.md) | How Laganor stores its own secrets |
| [Threat model](docs/threat-model.md) | Attackers, defences and accepted risks |
| [Jobs and chains](docs/jobs-and-chains.md) | Schedules, backup chains and retention |
| [REST API](docs/api.md) | Endpoints and conventions |
| [All documents](docs/) | Storage providers, engines, configuration, network, identity, monitoring |

## Build from source

Requires the .NET SDK pinned in `global.json` and Node.js from `src/Laganor.Web/.nvmrc`.

```sh
dotnet build Laganor.slnx -c Release
dotnet test Laganor.slnx -c Release
```

## Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md). Contributors sign the [Contributor License Agreement](CLA.md).

## Licence

[AGPL-3.0](LICENSE). Third-party components are listed in [NOTICE](NOTICE). A commercial licence and support are available from Logonsys: info@logonsys.com. The name and logo are covered by the [trademark policy](TRADEMARKS.md).

Report security issues privately as described in [SECURITY.md](SECURITY.md).
