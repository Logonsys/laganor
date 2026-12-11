# Recovering Laganor itself

This page is the procedure for the case that the machine running Laganor is
lost: the data directory, its database, the secret vault and the logs are gone,
but the backups on the storage targets are still there. It also lists what to
send when asking for support.

## What has to exist before the loss

Recovery needs three things, and none of them lives only on the Laganor
machine:

| What | Where it comes from | Kept where |
|---|---|---|
| The escrow file of every encryption key backups were made with, and its passphrase | *Encryption keys*, *Escrow copy* (or step 5 of the setup wizard); see [encryption-format.md](encryption-format.md) | away from the machine, for example printed on the recovery sheet and in a safe |
| The exported configuration | *System*, *Configuration*, *Export configuration*, or `GET /api/v1/configuration/export` | next to the escrow file |
| The secrets the configuration names | the database passwords, storage credentials and notification channel secrets | the organisation's password manager |

The configuration file contains no secret values. It lists the names of the
secrets that had a value when it was exported (`secretNames`), so the new
installation knows which values to ask for; see
[configuration.md](configuration.md#export-and-import). Export it again after
every change to sources, jobs, targets, channels or settings.

The old database is not needed: the catalog is rebuilt from the manifests on
the storage targets ([manifest-format.md](manifest-format.md)). Run history,
the audit log, users and API tokens are not recovered; they belong to the lost
installation.

## Procedure

1. Install Laganor on the new machine and finish the setup wizard. In the
   encryption key step choose *Import* and import the escrow file of the key
   that is to be the active key. Without the wizard: *Encryption keys*,
   *Import an escrow file*, with *make it the active key*.
2. Import the escrow files of older keys the same way (not active), if
   backups that are still kept were encrypted with them.
3. Open *Administration*, *System*. The box *Recovery of this installation*
   guides through the remaining steps one at a time:
   1. **Encryption key** is done when there is an active key.
   2. **Configuration**: choose the exported file and import it. Import works
      only while the installation has no sources, storage targets or
      notification channels; the settings in the file replace those the setup
      wizard stored. It writes everything or nothing.
   3. **Secrets**: every secret the imported configuration names that has no
      value yet is listed with its owner. Secrets that were empty in the old
      installation (for example the password of a source that signs in with
      the service account) are not asked for. Enter each value in the list and save it; it
      goes straight to the secret vault.
   4. **Catalog**: rebuild the catalog from each storage target that holds
      backups (*Rebuild from all storage targets*). The rebuild reads every manifest on the
      target and records the backups and their copies. With the command-line tool the same is
      `laganor local catalog rebuild`.
4. Check the result: the catalog lists the backups, the overview shows the
   last backup per source, and a restore of one database to a new name
   succeeds. The scheduler resumes with the next planned start.

The same steps work through the API: `GET /api/v1/system/recovery` reports the
state of each step, `POST /api/v1/configuration/import` answers with the
counts and `secretsToEnter`, and secrets are set with `PUT` on the source
(`password`), the storage target or the notification channel (`secrets`).

A recovery drill on a clean machine is part of the test suite
(`RecoveryTests` in `tests/Laganor.Server.Tests` and the recovery step of the
end-to-end test of the console): it exports the key and the configuration from
one installation, rebuilds a second one from them and the shared storage, and
restores a database there.

## Support bundle

*System*, *Support bundle*, *Create and download* (or
`POST /api/v1/system/support-bundle`, administrators only) builds one zip file
for a support request:

| File | Content |
|---|---|
| `manifest.json` | format `laganor-support-bundle`, version 1, creation time, product version, the list of files and whether logs were cut |
| `system.json` | the same as `GET /api/v1/system/info`: version, host name, run mode, data directory checks, database, vault, network, scheduler |
| `configuration.json` | the configuration export described above |
| `runs.json` | the last 200 runs with their results |
| `audit.json` | whether the audit chain is intact, and the last 500 records with time, action, outcome, target and detail |
| `logs/laganord-<date>.log` | the log files, newest first, at most 64 MB in total; a file that does not fit is cut from the front so that its newest lines remain |

Nothing in the bundle carries a secret value: the configuration names secrets
only, every text in runs and audit details goes through the same redaction as
the log files, and the log files were redacted when they were written. The
audit records in the bundle leave out the actor names and source addresses.
Host names, paths, database names and error messages are in it; look through
the file before sending it. Creating a bundle is recorded in the audit log as
`support-bundle.created`. The bundle is assembled in `private/tmp` and removed
as soon as the download ends.
