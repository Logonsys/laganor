# Changelog

All notable changes to Laganor are listed here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and versions follow
[Semantic Versioning](https://semver.org/). Each release section is also the
text of its GitHub release.

## [Unreleased]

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
