# Laganor

Laganor is an open-source database backup service. The planned goal is a single cross-platform service (`laganord`) for Windows, Linux and Docker. It will back up Microsoft SQL Server, PostgreSQL, MySQL and MariaDB databases, encrypt the backups on the client side, upload them to pluggable storage (file system, S3-compatible, Azure Blob, SFTP, Google Drive) and apply retention policies. It will be managed through an embedded web UI, a REST API and a command-line tool (`laganor`). Most of this is still being built: today SQL Server backups are encrypted while they stream to one or more storage targets (a local folder, mounted share or UNC path, an S3-compatible bucket, an Azure Blob container, or an SFTP server), every stored copy carries an encrypted manifest, and a catalog that can be rebuilt from those manifests drives retention and restore. The Google Drive provider is not implemented yet, and the embedded web console is a first, read-only skeleton: it signs in, shows the inventory, overview warnings, recent tasks, events and system information, but cannot yet change configuration or start backups.

**Status:** early development. Nothing here is ready for production use.

## Build and test

Requires the .NET SDK version pinned in `global.json` and Node.js 26 or later (the version in `src/Laganor.Web/.nvmrc`) with npm on the `PATH`: building `laganord` also builds the web console and embeds it. Pass `-p:LaganorSkipWebBuild=true` to build a server without the web console.

```sh
dotnet build Laganor.slnx -c Release
dotnet test Laganor.slnx -c Release
dotnet run --project src/Laganor.Cli -- --version
dotnet run --project src/Laganor.Server
```

## Documentation

- [Encrypted backup format](docs/encryption-format.md): file format, key ids, key escrow and keyring serialization, with test vectors, and offline decryption with `laganor decrypt`. A standalone reference decryptor is in [docs/reference](docs/reference/decrypt_laganor_backup.py).
- [Command-line tool](docs/cli.md): signing in with an API token or a password, every API operation as a command, waiting for long operations, and the local recovery commands.
- [Secret vault](docs/secret-vault.md): how Laganor stores its own secrets, the vault key protectors per platform and the key management services (AWS KMS, Azure Key Vault, Vault Transit, Google Cloud KMS), and their trust model.
- [Data directory](docs/data-directory.md): the layout of the data directory and its permission model.
- [Storage](docs/storage.md): storage providers and targets, the streaming upload pipeline, retries and bandwidth limits, the catalog and its rebuild, retention, restore with copy fallback, and the file system provider.
- [Azure Blob storage](docs/storage-azure-blob.md): the `azure-blob` provider: settings, authentication methods and minimum permissions, block uploads and their memory bound, checksums, access tiers and archive rehydration, immutability, soft delete and versioning.
- [SFTP storage](docs/storage-sftp.md): the `sftp` provider: settings, password and private-key sign-in, the pinned host key, atomic uploads, the probe, checks and minimum access.
- [S3 storage](docs/storage-s3.md): the `s3` provider for Amazon S3 and S3-compatible services: settings, IAM policies, multipart uploads and their memory bound, checksums, Object Lock, versioned buckets and lifecycle rules.
- [Backup manifest](docs/manifest-format.md): the encrypted manifest that commits every stored copy, and the object key layout.
- [Configuration and persistence](docs/configuration.md): bootstrap versus stored settings, the server host (start-up, run modes, logging, scheduler, health), the SQLite database, run history, audit log, export and import.
- [External secret sources](docs/external-secrets.md): reading passwords and keys from AWS Secrets Manager, Azure Key Vault, HashiCorp Vault or OpenBao and Google Secret Manager instead of Laganor's vault, per secret.
- [Notifications](docs/notifications.md): the events of backups and restores, channels by e-mail, webhook, Microsoft Teams and Slack, the webhook payload and its signature, retries and the delivery log.
- [Monitoring](docs/monitoring.md): the health endpoint, the Prometheus metrics with example alert rules and a Grafana dashboard, the Windows Event Log and syslog.
- [Recovery](docs/recovery.md): rebuilding a lost Laganor installation from the key escrow file, the exported configuration and the storage targets, and the support bundle.
- [Network and TLS](docs/network-and-tls.md): listen addresses, TLS modes, reverse proxies and HTTP hardening.
- [Identity and access](docs/identity-and-access.md): users, roles, sessions, CSRF, API tokens, first-run setup and recovery.
- [Web console](docs/web-ui.md): the embedded browser UI: architecture, build, development workflow, languages, themes, Content-Security-Policy constraints and tests.
- [PostgreSQL engine](docs/engine-postgresql.md): logical backups of PostgreSQL 13 to 19 with pg_dump and pg_dumpall, client tool installation, the backup role, preflight, managed services and restore.
- [MySQL and MariaDB engines](docs/engine-mysql-mariadb.md): engines `mysql` (MySQL 8.0 and later, Percona Server, managed MySQL) and `mariadb` (MariaDB 10.6 and later): logical per-schema dumps with the product's own client tools (installed separately, not bundled), accounts and grants, consistency, restore into a new schema, the backup account and tool installation.

## License

Laganor is free software: you can redistribute it and modify it under the terms of the
[GNU Affero General Public License, version 3](LICENSE) (`AGPL-3.0-only`). If you run a
modified version for users over a network, the licence requires you to offer them the
source code of that version. Third-party components and their licences are listed in
[NOTICE](NOTICE).

Organisations that cannot use software under the AGPL can obtain a commercial licence
from Logonsys.

Powered by Logonsys.
