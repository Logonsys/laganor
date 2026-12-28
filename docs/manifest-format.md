# Laganor backup manifest, version 1

Every copy of a backup on a storage target has a **manifest**: a small JSON
document that describes the artifact and that copy. It is stored next to the
data object it describes and is written last, so its presence is the commit
marker of the copy: a copy without a manifest is not a backup, only an
unfinished upload. The catalog in the database is a cache of the manifests and
can be rebuilt from them alone (`laganor local catalog rebuild`, see
[storage.md](storage.md)).

This document is normative. A change that older readers cannot ignore needs a
new `manifestVersion`.

## 1. Encoding and protection

- The manifest is UTF-8 JSON with camelCase member names. Readers accept at
  most 1 MiB of JSON.
- When backups are encrypted (`Encryption.Enabled`, the default), the JSON is
  encrypted with the encrypted backup format, version 1
  ([encryption-format.md](encryption-format.md)), under the same active master
  key as the data object. It is therefore confidential and authenticated: a
  manifest that was changed on the storage fails authentication, and a manifest
  that names a key the keyring does not hold cannot be read. Because it is an
  ordinary format version 1 file, `laganor decrypt` can open it offline with the
  key's escrow document.
- The encrypted manifest is named `manifest.json.enc`. When encryption is
  disabled, data objects and the manifest are stored unencrypted and the
  manifest is named `manifest.json`. An installation with encryption enabled
  refuses unencrypted manifests (`core.manifest-unencrypted`), so a plain
  manifest planted on the storage cannot point a restore at foreign data.
- Every copy is encrypted separately, with its own salt and nonce prefix, so
  the ciphertext and its hash differ between copies of the same artifact. The
  plaintext hash is what ties the copies of one artifact together.

## 2. Schema

| Member | Type | Meaning |
|---|---|---|
| `manifestVersion` | integer | `1`. A reader refuses any other value (`core.manifest-version-unsupported`). |
| `artifactId` | string | Artifact id: `yyyyMMddTHHmmssfffZ-` followed by 8 lower-case hexadecimal digits; the time is the UTC start of the backup. Sorts by time. |
| `productVersion` | string | Laganor version that wrote the artifact. |
| `engineId` | string | Database engine id, for example `sqlserver`. |
| `sourceId` | string | Id of the server profile (source) that was backed up. |
| `unit` | string | Name of the unit that was backed up: the database name for per-database backups. |
| `unitKind` | string | `database`, `instance` or `globals`. A `globals` unit holds the server-wide objects of an engine (PostgreSQL roles and tablespaces; MySQL and MariaDB accounts, roles and grants) and uses the reserved unit name `@globals`. A unit is identified by the pair (`unitKind`, `unit`), so a database that is literally named `@globals` is a different unit from the globals. |
| `backupKind` | string | `full`, `differential` or `log`: the kind the engine actually took (a log job that had to take a full records `full`). |
| `methodId` | string or null | Engine backup method id; `null` until engines declare method ids. |
| `startedUtc`, `finishedUtc` | string | ISO 8601 times of the start of the engine backup and of the end of hashing the artifact. |
| `targetId` | string | Storage target the copy was written to. A rebuild records the copy under the target it is read from, so copies that were moved between targets by hand are still found. |
| `createdUtc` | string | Time the copy was committed (the manifest written). |
| `plaintextSize` | integer | Total plaintext size of the artifact in bytes. |
| `plaintextSha256` | string or null | Upper- or lower-case hexadecimal SHA-256 of the plaintext when the artifact has one part; `null` for multi-part artifacts, whose hashes are per part. |
| `ciphertextSize` | integer | Total stored size of this copy in bytes. |
| `ciphertextSha256` | string or null | SHA-256 of the stored data object of this copy when the artifact has one part; `null` otherwise. |
| `dataObjectKey` | string or null | Storage key of the data object when the artifact has one part. |
| `encryption` | object or null | `null` when the copy is not encrypted; otherwise `formatVersion` (1), `keyId` (the master key id, grouped or plain hexadecimal) and `chunkSize` of the data objects. |
| `parts` | array | One entry per data object, at least one: `name` (the file name the engine produced and restore recreates; with a `.zst` suffix when Laganor compressed it, in which case the plaintext is one zstd frame of that file and the hashes and sizes are those of the compressed bytes), `key` (storage key), `plaintextSize`, `plaintextSha256`, `ciphertextSize`, `ciphertextSha256`, and optionally `decodedSize` (the size of the file before compression). |
| `engineMetadata` | object | Engine-specific facts, open-ended; keys are prefixed with the engine id. |
| `parentArtifactId` | string or null | Artifact this one depends on (backup chains): for a differential the full it is based on, for a log the previous log or the full that started the chain; `null` for full backups. See [jobs-and-chains.md](jobs-and-chains.md#2-chains). |
| `copyOnly` | boolean, optional | `true` for a copy-only full backup, which does not become the engine's differential base. Missing means `false`. |
| `jobId` | string or null, optional | Id of the backup job that produced the artifact (lower-case letters, digits and `-`, at most 32 characters); missing for artifacts written before jobs existed. A rebuilt catalog uses it to apply the job's retention. |

SQL Server produces one file per database, so its artifacts have exactly one
part and the top-level hash, size and key members repeat that part. Engines
that produce a directory or several files will write one part per file; the
format does not change for them.

## 3. Example

```json
{
  "manifestVersion": 1,
  "artifactId": "20261201T013000123Z-0a1b2c3d",
  "productVersion": "1.0.0",
  "engineId": "sqlserver",
  "sourceId": "erp",
  "unit": "Sales",
  "unitKind": "database",
  "backupKind": "full",
  "methodId": null,
  "startedUtc": "2026-12-01T01:30:00.123+00:00",
  "finishedUtc": "2026-12-01T01:34:10+00:00",
  "targetId": "nas",
  "createdUtc": "2026-12-01T01:35:02+00:00",
  "plaintextSize": 1073741824,
  "plaintextSha256": "6A09E667BB67AE853C6EF372A54FF53A510E527F9B05688C1F83D9AB5BE0CD19",
  "ciphertextSize": 1073746033,
  "ciphertextSha256": "D9AB5BE0CD196A09E667BB67AE853C6EF372A54FF53A510E527F9B05688C1F83",
  "dataObjectKey": "erp/Sales/20261201T013000123Z-0a1b2c3d/Sales_20261201_013000Z-0a1b2c3d.bak.enc",
  "encryption": {
    "formatVersion": 1,
    "keyId": "3f2a-91c0-77de-4b10-a5e2-0c93-1d47-be08",
    "chunkSize": 4194304
  },
  "parts": [
    {
      "name": "Sales_20261201_013000Z-0a1b2c3d.bak",
      "key": "erp/Sales/20261201T013000123Z-0a1b2c3d/Sales_20261201_013000Z-0a1b2c3d.bak.enc",
      "plaintextSize": 1073741824,
      "plaintextSha256": "6A09E667BB67AE853C6EF372A54FF53A510E527F9B05688C1F83D9AB5BE0CD19",
      "ciphertextSize": 1073746033,
      "ciphertextSha256": "D9AB5BE0CD196A09E667BB67AE853C6EF372A54FF53A510E527F9B05688C1F83"
    }
  ],
  "engineMetadata": {},
  "parentArtifactId": null
}
```

The test suite parses this example, so it stays valid.

## 4. Compatibility rules

- Readers ignore members they do not know. New optional members may be added
  without a version change.
- Readers refuse a `manifestVersion` other than the ones they implement. A
  change that alters the meaning of an existing member, removes a member or
  makes a new member mandatory requires a new version.
- Readers validate the document: a valid artifact id, a source and engine id,
  at least one part, valid storage keys, 64-digit hexadecimal hashes,
  non-negative sizes and, for encrypted copies, a valid key id and chunk size.
  A manifest that fails validation is reported as `core.manifest-invalid` and
  skipped by a catalog rebuild; it is never trusted partially.
- On restore, the manifest is read again and must describe the same artifact
  as the catalog (same artifact id, part name, plaintext size and hash),
  otherwise the copy is rejected with `core.manifest-mismatch` and the next copy
  is tried.

## 5. Object key layout

Every artifact gets its own folder on every target:

```
<storage prefix>/<unit>/<artifact id>/<file name>[.enc]
<storage prefix>/<unit>/<artifact id>/manifest.json[.enc]
```

- `<storage prefix>` is the source's `StoragePrefix`, or its id when no prefix
  is set. It may contain `/`.
- `<unit>` is the database name made portable: characters that are not allowed
  in file names on common file systems (`\ / : * ? " < > |` and control
  characters) become `_`, trailing dots and spaces become `_`, and Windows
  device names such as `CON` or `LPT1` get a leading `_`.
- `<file name>` is the name the engine gave the artifact, for example
  `Sales_20261201_013000Z-0a1b2c3d.bak`, plus `.enc` when it is encrypted. The
  eight digits are the end of the artifact id, so two backups that start in the
  same second have different names. Backups of Laganor 1.4.1 and earlier have
  names without them (`Sales_20261201_013000Z.bak`) and stay readable.

**Object names are not secret.** Anyone who can list a storage target sees the
source ids (or storage prefixes), the database names and the backup times in
the object names, even though the contents are encrypted. Choose storage
prefixes accordingly, and protect listing access to the storage like any other
metadata about your databases.
