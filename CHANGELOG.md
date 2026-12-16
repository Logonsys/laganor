# Changelog

All notable changes to Laganor are listed here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and versions follow
[Semantic Versioning](https://semver.org/). Each release section is also the
text of its GitHub release.

## [Unreleased]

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
