# External secret sources

Laganor keeps every secret it needs in its own [secret vault](secret-vault.md).
An organisation that already keeps passwords and keys in a central secret
manager can let Laganor read some of them from there instead. Each secret
decides on its own: a database password can come from HashiCorp Vault while a
storage key stays in Laganor's vault, and nothing changes for the secrets that
are not pointed elsewhere.

Supported sources:

| Kind | Reads | Sign-in |
|---|---|---|
| `aws-secrets-manager` | a secret by name or ARN; `SecretString`, or `SecretBinary` as raw bytes | the identity of the host (instance role, environment, shared profile), or an access key; optionally a role to assume |
| `azure-key-vault` | a secret by name, optionally `name/version` | managed identity (system or user assigned), workload identity, or a client secret |
| `hashicorp-vault` | a key-value secret, engine version 2 or 1, by path; works with OpenBao | a token, or AppRole (role ID and secret ID); the AppRole token is renewed by signing in again |
| `google-secret-manager` | a secret by name, optionally `name/version` (default `latest`) | application default credentials of the host, or a service account key |

The vault key itself can also be protected by a key management service; that
is a different feature and is described in
[secret-vault.md](secret-vault.md#45-key-management-services).

## 1. Sources

A secret source is stored in the database with its non-secret settings (address,
region, project, mount, sign-in method, ...). Its credentials (token, secret
ID, secret access key, client secret, service account key) are stored in
Laganor's vault as `secretsrc-<source id>-<field>` and never leave it. A
source cannot read its own credentials from another source.

Addresses must use https; plain http is accepted only for an address on the
same machine (for example a Vault agent on `127.0.0.1`). A HashiCorp Vault
source can name a CA certificate (PEM) for an internal certificate authority.

Each source has two times:

- **Read again every** (`refreshMinutes`, 1 to 1440, default 15): a value is
  used from memory for this long, then read again. A changed or revoked secret
  is noticed within this time.
- **Keep the last value for** (`maxStaleHours`, 0 to 720, default 24): while the
  source cannot be reached, the last value is used for at most this long. 0
  never uses a value that could not be read again.

## 2. References

A reference names the source, the path of the secret and, when the secret
holds several values, the field (a JSON property, for example `password`).
HashiCorp Vault keeps several values per secret, so a field is required there.

References are stored in the table `secret_references` under the name of the
Laganor secret they replace (for example `db-password-crm`,
`storage-<target>-<field>`, `notify-<channel>-<field>`). The database holds no
value, only the name, the source, the path and the field. Laganor's own
secrets (`backup-keyring`, `audit-chain-key`, `tls-self-signed`, the
authenticator secrets and the credentials of the sources) can never come from
outside.

Typing a value for a secret that has a reference replaces the reference; a
reference replaces a value that was stored in the vault. Saving a draft moves
the reference to the saved object; the value is never copied into the vault.

## 3. Reading

Nothing is read when a reference is saved. A value is read the first time it is
needed (a connection test, a check, a backup, a notification) and then kept in
memory only, never written to disk, the database or the log. A background
service reads every reference again when its time is up and logs a change of
state (unavailable, last value in use, available again).

| What happens | Result |
|---|---|
| the source answers with the value | used; the version is remembered |
| access refused (`secrets.access-denied`) or the secret is missing, disabled or deleted (`secrets.secret-not-found`) | the value is dropped at once; the secret is not available |
| the source cannot be reached (`secrets.source-unreachable`) or answers in a way Laganor does not understand | the last value is used until *keep the last value for* has passed, then dropped |
| the source is switched off or deleted | not available |

A secret that is not available makes the operation that needs it fail with
that code (a backup run fails with it, a check shows it); Laganor never falls
back to an older stored value or an empty password.

`POST /secret-sources/probe` reads a secret once to check the address, the
sign-in, the path and the field, and answers with the length and the version,
never the value.

## 4. Export and recovery

A configuration export (version 6 and later) carries the sources (settings only) and the
references. Their credentials are listed among the secret names to re-enter.
After an import into a clean installation, only the credentials of the sources
have to be entered; the secrets that come from them are then available without
entering any of them.

## 5. Monitoring

`laganor_external_secret_available`, `laganor_external_secret_stale`,
`laganor_external_secret_fetches_total` and
`laganor_external_secret_fetch_failures_total` are described in
[monitoring.md](monitoring.md). Changes to sources are audited as
`secret-source.created`, `.updated`, `.deleted`, a probe as
`secret-source.probed` and *Read all again now* as `secret-source.refreshed`.

## 6. Permissions in the source

Give Laganor's identity read access to the secrets it uses and nothing else:

- AWS: `secretsmanager:GetSecretValue` on those secrets, and `kms:Decrypt` on
  their key if it is a customer managed key.
- Azure: the *Key Vault Secrets User* role, or the *get* secret permission.
- HashiCorp Vault: a policy with `read` on `<mount>/data/<path>` (version 2) or
  `<mount>/<path>` (version 1).
- Google Cloud: *Secret Manager Secret Accessor* on those secrets.

## 7. Trust model

Whoever controls the source controls the secrets that come from it: they can
change or revoke them, and Laganor follows within *read again every*. Whoever
can read Laganor's vault can read the credentials of the sources and therefore
read those secrets too, so the protection of the vault and of the private
directory stays the same as without external sources. Secrets read from a
source live in the memory of the Laganor process while they are in use.
