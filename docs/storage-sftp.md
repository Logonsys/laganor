# SFTP storage provider

Kind `sftp` (`Laganor.Storage.Sftp`) stores backups on an SFTP server. It uses
SSH.NET (MIT licence, see `NOTICE`) and references `Laganor.Core` only.

## Settings

| Setting | Meaning |
|---|---|
| `host` | Server name or address. Required. |
| `port` | Default 22. |
| `userName` | The account Laganor signs in as. Required. |
| `authentication` | `password` (default) or `private-key`. |
| `root` | Absolute POSIX path of the folder that holds the backups, for example `/backups/laganor` (with a chrooted account the path inside the chroot). Required; it must exist. `.` and `..` segments and backslashes are refused (`sftp.root-not-absolute`). |
| `hostKeyFingerprint` | The confirmed host key as an OpenSSH SHA-256 fingerprint (`SHA256:` and 43 base64 characters). Required (`sftp.host-key-not-pinned`). |
| `connectTimeoutSeconds` | 5 to 300, default 30. |

Unknown settings are refused (`sftp.unknown-setting`).

## Secrets

| Secret | Used with |
|---|---|
| `password` | `authentication: password` |
| `private-key` | `authentication: private-key`; OpenSSH, PEM (PKCS#1) or PKCS#8 text |
| `passphrase` | an encrypted private key |

Secrets are read from the vault when the storage is created. The private key
bytes are zeroed after parsing; a key that cannot be read (wrong format or
passphrase) is `sftp.private-key-invalid` and nothing is sent to the server.
The password and the passphrase are removed from every error message.

## Host key

The host key is pinned. On every connection the key the server presents is
compared with `hostKeyFingerprint` (constant-time comparison of the
fingerprint); any other key ends the connection before credentials are sent and
is the permanent failure `sftp.host-key-mismatch`, whose message names the
presented fingerprint and key type. A changed key is never accepted silently:
the administrator has to confirm the new fingerprint, which changes the target.

To confirm a key the first time, `IStorageHostKeyScanner.ScanHostKeyAsync`
connects without credentials (the `none` method), records the key the server
presents, refuses it and returns its type, size and fingerprint. The console's
**Test connection** does this when no key is confirmed yet and shows the key to
compare with the fingerprint the server administrator gives
(`ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub` on the server).

## Behaviour

- **Atomic publish**: a put creates the missing folders, writes
  `.laganor-partial-<random>` next to the final name, flushes it and renames it
  over the final name with the `posix-rename@openssh.com` extension (atomic
  replace). Servers without the extension get a delete of the old file followed
  by a rename. A failed or cancelled put deletes its partial file; the first put
  of a storage instance deletes partial files older than an hour that a crash
  left behind. Listings never show `.laganor-` files.
- **Restartable, not resumable**: like the file system provider, a failed upload
  is retried from the start by Core's retry policy with a new partial file.
- **Listing, reading and deleting** work below the root only; symbolic links are
  not followed in listings; deleting the last file of a folder removes the
  empty folders above it up to the root. Reads honour an offset.
- **Probe**: a 1 MiB file in `.laganor-probe/` is written, read back, compared
  and deleted. Free space comes from the `statvfs@openssh.com` extension when
  the server offers it, and the clock difference from the modification time
  the server gave the probe file.
- **Checks**: besides the common checks, the host key, the clock difference and
  the folder's mode (writable by the group or by everyone is a warning) are
  reported. SFTP cannot lock files; the protection check says so.
- **Errors**: refused credentials are `sftp.authentication-failed`, a missing
  root `sftp.root-missing`, network failures `sftp.unreachable` (transient), a
  refused operation `storage.access-denied`.
- Capabilities: atomic publish, strongly consistent listing, ranged reads; no
  immutability and no checksums from the server.

## Minimum access

`GET /api/v1/storage-target-drafts/{id}/access-policy` returns the commands for
the server: create the root owned by the account with mode 0700, and a
`Match User` block for `sshd_config` that forces `internal-sftp` and turns off
forwarding and tunnels.

## Tests

`tests/Laganor.Storage.Sftp.Tests` runs the storage contract suite against a
real OpenSSH server in a container (`atmoz/sftp:alpine`) with password and
private-key sign-in, and tests the pinned host key, an encrypted key, atomic
upload, clean-up after a failed upload, the probe and the checks.
