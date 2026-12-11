# Laganor secret vault, format version 1

Laganor keeps every secret it needs at run time (the backup keyring, database
passwords, storage credentials, notification tokens) in one encrypted file,
the **secret vault**. This document specifies the vault file, how the key that
encrypts it is protected on each platform, how updates stay atomic across
processes, and what each protection mode does and does not defend against.

The keywords MUST, MUST NOT, SHOULD and MAY are used as in RFC 2119. Integers
are unsigned and big-endian; `a || b` is concatenation. AES-256-GCM and
HKDF-SHA256 are used exactly as in [encryption-format.md](encryption-format.md),
section 1.

## 1. Files

All vault files live in the private directory `private/` under the data
directory root (`LAGANOR_HOME`, by default `%ProgramData%\Laganor` on Windows
and `/var/lib/laganor` on Linux). The layout and permission model of the data
directory are described in [data-directory.md](data-directory.md).

| File | Purpose |
|---|---|
| `secrets.vault` | the vault (section 3) |
| `secrets.vault.previous` | safety copy of the vault as it was before the last write (section 6) |
| `secrets.vault.lock` | lock file; never deleted, its content is irrelevant (section 5) |
| `secrets.vault.tmp-<hex>`, `secrets.vault.previous.tmp-<hex>` | short-lived files of a write in progress; stale ones are deleted by the next write |
| `secrets.vault.dpapi`, `secrets.vault.dpapi.pending` | DPAPI-wrapped vault key (`dpapi` protector only, section 4.1) |
| `secrets.vault.<id>`, `secrets.vault.<id>.pending` | vault key wrapped by a key management service (`aws-kms`, `azure-key-vault`, `hashicorp-transit`, `gcp-kms`, section 4.5) |
| `vault.key`, `vault.key.pending` | raw vault key (`keyfile` protector only, section 4.2; the path is configurable) |

The Laganor database (`laganor.db` and its SQLite companion files) shares the
private directory but is not part of the vault.

The safety copy is deliberately not named `*.bak`: `.bak` is the extension of
SQL Server backups, and a vault copy must never be mistaken for a database
backup or picked up by retention.

There is no plaintext mode, neither for development nor behind a flag. A vault
can only be created and opened through a vault key protector.

## 2. Vault key

The **vault key** is 32 bytes from a CSPRNG. It is never stored in the clear
next to the vault unless the operator explicitly chooses the `keyfile`
protector (section 4.2), and even then it is a separate, separately protected
file whose location can be moved off the data volume.

The **vault key id** is

```
vault_key_id = HKDF-SHA256(ikm = vault key, salt = empty, info = "Laganor vault key id v1", L = 16)
```

It is not secret. It is shown in the vault status and lets Laganor tell a wrong
key from a damaged file. The label differs from the master key id label, so a
vault key and a backup master key with the same bytes have different ids.

The key that actually encrypts the vault is derived from the vault key:

```
content_key = HKDF-SHA256(ikm = vault key, salt = empty, info = "Laganor vault v1", L = 32)
```

## 3. Vault file layout

```
vault  = header || ciphertext || tag
```

| Offset | Size | Field | Value |
|---:|---:|---|---|
| 0 | 4 | magic | ASCII `LGNV` (`4c 47 4e 56`) |
| 4 | 1 | format version | `1` |
| 5 | 1 | protector id length `n` | 1 .. 32 |
| 6 | `n` | protector id | ASCII, `a-z`, `0-9` and `-`, for example `dpapi` |
| 6 + `n` | 16 | vault key id | section 2 |
| 22 + `n` | 12 | nonce | random, fresh for every write |
| 34 + `n` | ... | ciphertext | same length as the payload |
| end - 16 | 16 | tag | GCM tag |

The header is the first `34 + n` bytes, including the nonce. It is the
associated data of the encryption:

```
ciphertext || tag = AES-256-GCM-Encrypt(content_key, nonce, payload, aad = header)
```

Every write generates a new random 96-bit nonce. A vault key is used for very
few writes (one per configuration change), far below the 2^32 random-nonce
limit for GCM; rotating the vault key (section 7) resets the count.

### 3.1 Payload

```
payload = created (int64) || updated (int64) || count (uint32) || entry_1 || ... || entry_count
entry   = name_length (uint8) || name (ASCII) || value_length (uint32) || value
```

- `created` and `updated` are Unix time in milliseconds, UTC.
- Entries are sorted by name in ordinal byte order; names are unique.
- A name is 1 to 128 characters of `a-z`, `0-9` and `-`, and does not start or
  end with `-` (the same rule as server ids).
- A value is at most 1 MiB; a vault holds at most 4096 secrets and the whole
  file is at most 16 MiB.
- Nothing follows the last entry.

### 3.2 Reading

A reader processes the file in this order and stops at the first failure:

1. Files larger than 16 MiB: **corrupted** (checked before reading).
2. Magic is not `LGNV`, the file ends inside the fixed header, the protector id
   length or characters are invalid, or the file is shorter than header plus
   tag: **corrupted**.
3. Version is not 1: **unsupported version** (checked right after the magic, so
   a later version may change everything after it).
4. The protector id differs from the configured protector: **protector
   mismatch**. Laganor never re-keys silently; changing the protector is an
   explicit operation (section 7).
5. The configured protector supplies the vault key; its id differs from the
   header's vault key id: **wrong key** (or, if a pending key matches, the
   interrupted rotation is completed first; section 6).
6. GCM decryption fails: **corrupted**. Any change to any header byte, the
   ciphertext or the tag ends here or earlier.
7. The authenticated payload violates section 3.1: **corrupted**.

Nothing is returned unless all seven steps pass. A reader never returns part of
a vault.

## 4. Vault key protectors

A protector supplies the vault key. Its id is recorded in the vault header.

| Id | Platforms | Where the key lives | Generates keys |
|---|---|---|---|
| `dpapi` | Windows | `secrets.vault.dpapi`, wrapped with DPAPI (machine scope) | yes |
| `keyfile` | all | a raw 32-byte file, default `vault.key` in the private directory | yes |
| `env` | all, intended for containers | `LAGANOR_VAULT_KEY` or the file named by `LAGANOR_VAULT_KEY_FILE` | no |
| `systemd` | Linux | `$CREDENTIALS_DIRECTORY/laganor-vault-key` | no |
| `aws-kms`, `azure-key-vault`, `hashicorp-transit`, `gcp-kms` | all | `secrets.vault.<id>`, wrapped by a key in a key management service | yes |

### 4.1 `dpapi`

The vault key is wrapped with `ProtectedData.Protect(key, entropy,
DataProtectionScope.LocalMachine)` and stored in `secrets.vault.dpapi`:

```
dpapi_file = "LGVD" || u8(1) || u8(32) || entropy (32 bytes) || uint32(blob length) || DPAPI blob
```

The 32 bytes of entropy are random and new every time a key is wrapped.

**Trust model.** Machine-scope DPAPI lets *any process on this machine* unwrap
the blob. That is what allows the service account to read it and an
administrator to recover it, and it means DPAPI here protects against copying:
the blob is useless on another machine or from a disk image without the
machine's DPAPI master keys. The entropy is stored next to the blob, so it only
stops other software from unwrapping arbitrary blobs it did not read from this
file; it is not an access control. **The access control is the ACL of the data
directory** (section 8): only SYSTEM, the Administrators group, the account
that created the vault and the additional accounts it was explicitly granted to
(for example the service account) can read the blob. Anyone who can read the
private directory, or run code as an administrator or as SYSTEM, can read every
secret.

### 4.2 `keyfile`

The vault key is the raw content (exactly 32 bytes) of a key file. The path is
`Secrets:KeyFile`, by default `vault.key` in the private directory.

- On Unix the file MUST be owned by the account Laganor runs as and MUST NOT
  grant any permission to group or others (0600 or stricter). Laganor creates it
  with mode 0600 and **refuses to use it otherwise** (`core.vault-key-insecure`).
  The owner is read with `statx` on Linux; where that is not available the
  owner is proven by changing the file's mode to its current value, which only
  the owner can do; a process running as root on such a system cannot prove
  ownership and refuses the file.
- On Windows the file gets the ACL of the private directory (section 8); a
  key file that grants access to an account that is not expected is refused.
  An account granted with `additionalPrincipals` must therefore also be listed
  in `Secrets:PrivateDirectoryAccounts` for every process that opens the key
  file.

If the key file's directory does not exist, Laganor creates it with the same
hardening as the private directory; an existing directory is left as it is.

A pre-provisioned key file (for example from configuration management) is
used for a new vault. A missing key file is never regenerated for an existing
vault: that would make the vault unreadable, so Laganor reports
`core.vault-key-unavailable` instead.

**Trust model.** Whoever can read the key file and the vault can read every
secret. With the default location both are in the same 0700/ACL-protected
private directory, so the protection equals the directory permissions; it adds nothing
against root or an administrator. Placing the key file on another volume (for
example removable or network storage mounted only while the service runs)
separates a stolen disk image from the key.

### 4.3 `env`

The key is the standard base64 encoding of 32 bytes, either in
`LAGANOR_VAULT_KEY` or in the file named by `LAGANOR_VAULT_KEY_FILE` (Docker and
Kubernetes secrets). Surrounding whitespace is ignored. Setting both variables
is an error (`core.vault-key-sources-conflict`); missing or malformed keys are
`core.vault-key-unavailable` and `core.vault-key-malformed`. Laganor never
writes this key anywhere.

Generate a key with `openssl rand -base64 32`.

**Trust model.** The vault on disk is useless without the key, so a copied
volume or backup of the data directory reveals nothing. Whoever can read the
process environment (`/proc/<pid>/environ` as the same user or root, `docker
inspect` for a variable) or the secret file can read every secret. Prefer
`LAGANOR_VAULT_KEY_FILE` with an orchestrator secret over the variable.

### 4.4 `systemd`

The key is read from the credential `laganor-vault-key` in
`$CREDENTIALS_DIRECTORY`, provided by the unit with `LoadCredential=` or
`LoadCredentialEncrypted=`. The content is base64 as for `env`. A missing
directory variable or credential is `core.vault-key-unavailable`.

```ini
[Service]
LoadCredentialEncrypted=laganor-vault-key:/etc/credstore.encrypted/laganor-vault-key
```

**Trust model.** With `LoadCredentialEncrypted=` the key is encrypted at rest
with the host's credential key (and the TPM, where present), so neither the
vault nor the credential file alone reveals anything off this host. While the
service runs, the decrypted credential is readable by the service user and by
root. An attacker needs root on the running host, or the host's credential key
together with the encrypted credential and the vault.

### 4.5 Key management services

With these protectors Laganor generates the vault key itself and asks a key
management service to wrap it; only the wrapped key is stored, in
`secrets.vault.<id>`. Opening the vault asks the service to unwrap it again, so
the vault opens only while the host may use that key. They are configured with
bootstrap settings, because the vault is opened before the database:

| Id | Settings | Key reference recorded | Credentials |
|---|---|---|---|
| `aws-kms` | `Secrets:AwsKms:KeyId` (key ID, ARN or alias), `Region`, `ServiceUrl` (private endpoint) | the configured key | the default AWS chain of the host (instance role, environment, profile) |
| `azure-key-vault` | `Secrets:AzureKeyVault:KeyId` (key identifier, with or without version), `Algorithm` (default `RSA-OAEP-256`) | the versioned key identifier used to wrap | `DefaultAzureCredential` (managed identity, workload identity, environment) |
| `hashicorp-transit` | `Secrets:HashiCorpTransit:Address`, `KeyName`, `Mount` (default `transit`), `Namespace`, `CaFile`; `TokenFile`, or `RoleId` with `SecretIdFile` and `AuthMount` (default `approle`), or `VAULT_TOKEN` | `<mount>/<key name>` | the token or AppRole above |
| `gcp-kms` | `Secrets:GcpKms:KeyName` (`projects/.../cryptoKeys/...`) | the configured key | application default credentials of the host |

The wrapped key file is:

```
wrapped_file = "LGVW" || u8(1) || u8(n) || protector id (n bytes)
             || uint16(r) || key reference (r bytes, UTF-8)
             || uint32(b) || blob (b bytes, as returned by the service)
```

A file whose protector id differs from the configured protector, whose
version is not 1 or whose lengths do not add up is `core.vault-key-malformed`.
The wrap is bound to Laganor: AWS KMS uses the encryption context
`laganor=vault-key`, Google Cloud KMS the additional authenticated data
`Laganor vault key v1`; Azure Key Vault and Vault Transit wrap with the key
alone. An Azure key identifier without a version is resolved to the current
version before wrapping, and the wrapped file records the exact version, so
rotating the key in Key Vault does not lock the vault out.

The unwrapped key is kept in memory for `Secrets:KeyCacheMinutes` (default 60,
0 to 1440; 0 asks the service for every vault operation). When that time is
over and the service refuses or cannot be reached, every vault operation fails
with `core.vault-key-unavailable` (or `core.vault-key-unwrap-failed` for a
wrapped key the service rejects); Laganor never falls back to another key.
`RotateKey` and `ChangeProtector` work as for `dpapi` and `keyfile`.

**Trust model.** Neither the vault nor a backup of the data directory reveals
anything without permission to use the key. Revoking that permission closes the
vault within the cache time. While the service runs, the vault key is in the
memory of the process, as with every protector; whoever can act as the host's
identity against the service can unwrap the key.

The key needs these permissions for Laganor's identity: AWS `kms:Encrypt`,
`kms:Decrypt`; Azure `get`, `wrapKey`, `unwrapKey` (for example *Key Vault
Crypto Service Encryption User*); Vault Transit `update` on
`<mount>/encrypt/<key>` and `<mount>/decrypt/<key>`; Google
`cloudkms.cryptoKeyVersions.useToEncrypt` and `useToDecrypt` (*Cloud KMS
CryptoKey Encrypter/Decrypter*).

### 4.6 Selecting a protector

The bootstrap setting `Secrets:Protector` is `auto` (the default) or one of the
ids above. The environment variable `LAGANOR_VAULT_PROTECTOR` overrides the
setting. `auto` picks the first that applies:

1. `env`, if `LAGANOR_VAULT_KEY` or `LAGANOR_VAULT_KEY_FILE` is set;
2. `systemd`, if `$CREDENTIALS_DIRECTORY/laganor-vault-key` exists;
3. `dpapi`, on Windows;
4. `keyfile`.

The key management protectors are never chosen by `auto`; they are used only
when named.

`auto` does not look at the vault: if the vault was written with a different
protector, opening it fails with `core.secret-vault-protector-mismatch`.

## 5. Concurrency

Every operation, reads included, holds an exclusive lock on
`secrets.vault.lock` (opened with no sharing; on Unix .NET implements this with
`flock`). Waiting is bounded by `Secrets:LockTimeout` (default 30 s); after that
the operation fails with `core.secret-vault-lock-timeout`. Because the server
and the command-line tool take the same lock, a read-modify-write in one
process cannot lose a change made by another. Setting
`DOTNET_SYSTEM_IO_DISABLEFILELOCKING` disables this locking in .NET on Unix and
MUST NOT be used with Laganor.

`ISecretStore.Update(name, transform)` runs the transform under that lock with
the current value and writes its result, so callers such as the keyring never
read and write in two separate steps.

## 6. Atomic writes and crash safety

A write:

1. serializes and encrypts the new vault and writes it to
   `secrets.vault.tmp-<hex>`, then flushes it to disk;
2. writes the previous vault to `secrets.vault.previous.tmp-<hex>`, flushes it
   and renames it over `secrets.vault.previous`;
3. renames the temporary vault over `secrets.vault`.

Renames within one directory are atomic, so after a crash `secrets.vault` is
either the old or the new vault, never a mix. Directory entries are not
explicitly flushed, so a power failure right after a write may lose that last
write, but not the vault.

**Changing the vault key** (initial creation with a generating protector,
rotation, change of protector) adds one step on each side: the new key is first
stored as the protector's *pending* key (`*.pending`), then the vault is
written, then the pending key replaces the current one. When a vault is opened,
a vault key id that matches the pending key but not the current one means that
the last write completed but the promotion did not; Laganor finishes the
promotion. A pending key that does not match is left over from a write that
never completed and is deleted.

A vault file that is missing while `secrets.vault.previous` exists is never
recreated silently: every operation fails with `core.secret-vault-missing`
until an operator restores the copy (rename it back) or removes it.

### 6.1 The safety copy

`secrets.vault.previous` is the vault as it was before the last write.
Normally it is literally the prior ciphertext. When the last write changed the
vault key, the prior ciphertext would be unreadable once the old key material
is replaced, so the copy is instead the prior content encrypted again under the
new key. Either way, it can be restored by stopping Laganor and renaming it to
`secrets.vault`.

## 7. Maintenance operations

`ISecretVault` (implemented by `VaultSecretStore`) offers:

| Operation | Effect |
|---|---|
| `Initialize(hardenExistingDirectory, additionalPrincipals)` | creates an empty vault; fails if one exists. `additionalPrincipals` names accounts (Windows account names or SIDs) that are granted the private directory, and through it the vault and its key material, besides the default accounts (section 8) |
| `GetStatus()` | protector id (configured and recorded), vault key id, format version, created and updated time, number of secrets, whether a safety copy exists, the hardening check and, instead of throwing, the error code if the vault cannot be opened |
| `RotateKey()` | re-encrypts the vault under a new vault key; only for protectors that store keys (`dpapi`, `keyfile`) |
| `ChangeProtector(target)` | re-encrypts the vault under a key from `target`: a new key for `dpapi` and `keyfile`, the supplied key for `env` and `systemd`. The configuration must then name `target` |

The status never contains secret names or values.

Secrets that Laganor itself creates in the vault: `backup-keyring` (the backup
master keys), `audit-chain-key` (the audit log HMAC key), `tls-self-signed`
(the private key and certificate of the self-signed TLS certificate, see
[network-and-tls.md](network-and-tls.md)), `totp-<user id>` (the 20-byte
authenticator secret of a user's second sign-in step) and
`totp-pending-<user id>` (the same during an enrolment that is not confirmed
yet), see [identity-and-access.md](identity-and-access.md#second-sign-in-step).
These names are not a format change; the vault layout is unchanged.

The key material of the old protector is not deleted by `ChangeProtector`.
Remove it once the new configuration works.

## 8. Private directory hardening

Only the private directory is hardened; the data directory root and the
staging directory next to it are not (see [data-directory.md](data-directory.md)).

| Platform | Applied | Checked |
|---|---|---|
| Windows | DACL protected (inheritance disabled); full control for SYSTEM, BUILTIN\Administrators, the account the process runs as and the additional accounts, inherited by files and subdirectories; nothing else | inheritance enabled, or an allow entry for any account that is not expected |
| Unix | directory mode 0700; files created 0600 | directory or any file directly in it grants group or other permissions; directory not owned by the effective user |

**Expected accounts.** A check treats SYSTEM, BUILTIN\Administrators, the
account the process runs as, the accounts listed in the bootstrap setting
`Secrets:PrivateDirectoryAccounts` and the accounts passed to the call as
expected.

**Additional accounts (Windows).** Setup code that runs as an administrator
for a Windows service that runs under another account (for example
`NT SERVICE\laganord` or a domain service account) passes that account as
`additionalPrincipals` to `IDataDirectoryHardening.Apply` or
`ISecretVault.Initialize`. Unknown account names are rejected before anything
is changed. When additional accounts are given and the process runs elevated,
the administrator's own account is not added individually (it already has
access through BUILTIN\Administrators), so the directory does not end up
listing a personal account that the service would report as unexpected.

Files that Laganor creates inside a directory with a protected ACL (the vault,
its safety copy, the wrapped key, the key file, the database) inherit that
directory's ACL, so a file written later by the administrator's command-line
tool still grants the service account, and a file written by the service still
grants the administrators. Files created elsewhere (for example a key file in
a directory that is not hardened) get an explicit protected ACL with the
default accounts and those in `Secrets:PrivateDirectoryAccounts`.

**Additional accounts (Unix).** Unix has no per-account grant in the mode
bits, and widening the directory to a group would weaken the owner-only rule
that the key file check depends on. `Apply` therefore refuses additional
accounts with `NotSupportedException`; run Laganor commands as the service
account instead (for example `sudo -u laganor laganor ...`), as is usual for
database services. `Secrets:PrivateDirectoryAccounts` is ignored on Unix.

Hardening is applied when the vault is created:

- an existing private directory whose owner is not one of the expected
  accounts (Windows) or not the effective user (Unix) is never hardened or
  used: creation fails with `core.private-directory-foreign-owner`
  ([data-directory.md](data-directory.md)), even with
  `hardenExistingDirectory: true`, because the owner could change the
  permissions back at any time;
- if Laganor creates the private directory, or the directory contains nothing
  but Laganor's own entries (`locks`, `logs`, `secrets.vault*`, `vault.key*`,
  `laganor.db*`, `setup-token*`), it is hardened;
- otherwise the directory is used only if the check passes; if it does not,
  creation fails with `core.secret-vault-directory-not-owned` unless
  `Initialize(hardenExistingDirectory: true)` is called explicitly. This avoids
  changing the permissions of a directory Laganor does not own, for example a
  misconfigured `LAGANOR_HOME` pointing at a shared folder.

Later starts only check. A weaker directory is reported as warning findings
(`core.hardening-inherits-permissions`,
`core.hardening-other-accounts-have-access`, `core.hardening-mode-too-open`,
`core.hardening-wrong-owner`, `core.hardening-check-failed`,
`core.hardening-path-missing`) in the vault status; Laganor does not change it.

## 9. Buffer ownership

- `GetBytes` returns a new array. The caller owns it and SHOULD zero it after
  use (`CryptographicOperations.ZeroMemory`).
- `SetBytes` copies the caller's array and never modifies it; the caller keeps
  ownership.
- `Update` passes the transform a copy of the current value (or `null`). The
  store zeroes that copy after the transform returns; the transform MUST NOT
  keep it. The array the transform returns is handed over to the store, which
  zeroes it after writing. Returning the very array it was given means "no
  change" and writes nothing; returning `null` deletes the secret; throwing
  aborts the update without writing.
- The store zeroes every plaintext buffer it allocates, including the decrypted
  payload and the vault key.
- `GetString` and `SetString` go through .NET strings, which cannot be zeroed;
  use the byte methods for long-lived key material.

## 10. Error codes

| Code | Meaning |
|---|---|
| `core.secret-vault-corrupted` | not a vault, truncated, too large, failed authentication or malformed payload |
| `core.secret-vault-unsupported-version` | unknown format version |
| `core.secret-vault-wrong-key` | the protector's key does not match the vault key id (also reported if that header field was altered) |
| `core.secret-vault-protector-mismatch` | the vault was written with another protector |
| `core.secret-vault-lock-timeout` | the lock was not acquired in time |
| `core.secret-vault-missing` | the vault is missing but its safety copy exists |
| `core.secret-vault-already-initialized` / `core.secret-vault-not-initialized` | maintenance preconditions |
| `core.secret-vault-directory-not-owned` | refusing to create the vault in a foreign, weak directory |
| `core.secret-vault-too-large` | a secret, the number of secrets or the vault exceeds its limit |
| `core.vault-key-unavailable` | the protector has no key (file, variable or credential missing or unreadable) |
| `core.vault-key-malformed` | the key material has the wrong length or encoding |
| `core.vault-key-insecure` | the key file is accessible to others or owned by someone else |
| `core.vault-key-unwrap-failed` | DPAPI could not unwrap the key (altered, or from another machine) |
| `core.vault-key-sources-conflict` | both `LAGANOR_VAULT_KEY` and `LAGANOR_VAULT_KEY_FILE` are set |
| `core.vault-key-rotation-unsupported` | the protector takes its key from outside Laganor |
| `core.vault-protector-unknown` / `core.vault-protector-unavailable` | the selected protector does not exist / is not available on this host |
