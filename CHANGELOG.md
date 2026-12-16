# Changelog

All notable changes to Laganor are listed here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and versions follow
[Semantic Versioning](https://semver.org/). Each release section is also the
text of its GitHub release.

## [Unreleased]

## [1.3.0]

### Added

- Laganor reaches the staging folder on the SQL Server machine by itself, with
  its own SMB client (SMB 2.0.2 to 3.1.1, signing, AES encryption). A container
  or Linux installation needs no mount and no change to `compose.yaml`.
- The staging step creates a setup script for the SQL Server machine: it
  creates a local user or uses an existing account, the folder, the share and
  a firewall rule for Laganor's address only, then tests the share. The console
  turns green when Laganor reaches it.
- A second source on the same machine reuses the share without another step.
- The connection step can create the backup login with a sysadmin sign-in that
  is used once and not stored.
- New check: Laganor reaches the staging share, with one short fix per failure.

### Changed

- Hints, fixes and warnings in the console are one short sentence each.
- In a container, a staging folder that cannot be written points to the share
  on the SQL Server machine.

### Security

- An Operator could test an unsaved connection that named an existing source
  and another host, and Laganor sent the source's stored password to that host.
  The stored password is now used only for the saved server.
- Binary log names from a MySQL or MariaDB server could be read by
  `mysqlbinlog` as options. Names must now be plain file names.
- ASP.NET data protection keys stay in memory and are never written to disk.
- The keys page warns when the vault key is a file in the data folder.
- Release builds no longer use the Actions cache.
- Every change to a JSON document stored in the database now needs a
  migration, so an older Laganor refuses the database instead of failing to
  read it.
- New document: [threat model](docs/threat-model.md).

## [1.2.0]

### Added

- Retention can keep every backup of the last N days; new targets keep 30
  days. Thinning out by calendar stays available, and jobs can set either rule.
- A job can start at several times of the chosen days, for example 08:00,
  12:00, 16:00 and 22:00, without a cron expression.
- The databases step has a switch that turns every user database on or off.
- The Google Drive connection step lists the preparation in Google Cloud.

### Changed

- In a container, a staging folder that cannot be written points to mounting
  the share in `compose.override.yaml`; the container guide has a verified SMB
  example.
- The Turkish texts call log backups "log" instead of the word that also means
  daily.
- The staging step says that a service account without a network identity
  writes only to folders on its own machine.

### Fixed

- Values typed into the add source form before the engines were loaded were
  lost.

## [1.1.0]

### Added

- A mail server set up once under Notifications; e-mail channels can send
  through it instead of their own settings.
- First steps on the server page: storage target, source and backup job, until
  all three exist.
- The staging folder can be on the SQL Server machine when both machines run
  Windows, with a script for that machine; the checks recommend the layout that
  works and offer the other one.
- The install scripts ask for another port when 8443 is in use and keep the
  chosen port in `.env`.

### Changed

- The staging folder step fills in both paths from what it detected, names the
  SMB requirement (TCP port 445) and warns when the Laganor machine cannot find
  the account SQL Server writes as.
- The SQL Server connection step names the permissions the account needs, and
  a permission that is missing names the role that grants it.
- The Google Drive connection explains where the redirect address comes from,
  warns before connecting when the console was opened with an IP address or a
  local name, and shows the 7-day limit of an app in Testing status up front.

### Fixed

- SQL Server logins created by provisioning could back up but not verify the
  backups; provisioning now grants `CREATE ANY DATABASE`, and the checks warn
  when a login lacks it.

## [1.0.0]

First release.

- Backups of PostgreSQL, SQL Server, MySQL and MariaDB through pluggable engines:
  full, differential and log backups where the engine has them, whole-server
  PostgreSQL backups with WAL, and point-in-time restores.
- Client-side encryption with escrowed keys, compression, and storage on file
  systems and shares, S3-compatible storage, Azure Blob, SFTP and Google Drive,
  with object lock where the storage offers it.
- Jobs with schedules, chains and retention, restore drills, notifications,
  monitoring, a web console in English and Turkish, a REST API and the `laganor`
  command-line tool.
- Container image, deb and rpm packages with a systemd unit, and an MSI for
  Windows.
