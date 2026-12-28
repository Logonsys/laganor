# Laganor encrypted backup, format version 1

This document specifies the file format Laganor uses to encrypt backups, the
key identifiers it uses, the passphrase-protected key escrow format, and the
serialization of the keyring. It is written so that the format can be
implemented without reading Laganor's code. A standalone reference decryptor
lives in [`reference/decrypt_laganor_backup.py`](reference/decrypt_laganor_backup.py).

The keywords MUST, MUST NOT, SHOULD and MAY are used as in RFC 2119.

## 1. Conventions

- All integers are unsigned and big-endian.
- `a || b` is byte-string concatenation. `x[i, j)` is the byte range of `x`
  starting at offset `i` and ending before offset `j`.
- Text labels are ASCII without a terminator; for example `"Laganor backup v1"`
  is the 17 bytes `4c 61 67 61 6e 6f 72 20 62 61 63 6b 75 70 20 76 31`.
- `HKDF-SHA256(ikm, salt, info, L)` is HKDF as defined in RFC 5869 with
  HMAC-SHA-256 (extract, then expand to `L` bytes). An empty salt is, as RFC
  5869 specifies, equivalent to 32 zero bytes.
- `AES-256-GCM` is GCM as defined in NIST SP 800-38D with a 32-byte key, a
  12-byte (96-bit) nonce and a 16-byte (128-bit) tag.
- Encrypted backup files carry the extension `.enc` appended to the name of the
  plaintext artifact (for example `Sales_20261201_010000Z-0a1b2c3d.bak.enc`).

## 2. Master keys and key ids

A **master key** is 32 bytes produced by a cryptographically secure random
number generator.

The **key id** of a master key `K` is

```
key_id = HKDF-SHA256(ikm = K, salt = empty, info = "Laganor key id v1", L = 16)
```

The key id depends only on the key, so the same key imported on another
machine (for example from escrow) has the same id. The key id is not secret.
Its human-readable form is lower-case hexadecimal in eight groups of four
digits separated by hyphens, for example
`032f-9765-0206-c1e3-518d-98f1-84f4-e33d`. Machine-readable documents use the
32 hexadecimal digits without separators.

## 3. File layout

An encrypted file is a 97-byte header followed by one or more chunk records.

```
file   = header || record_0 || record_1 || ... || record_n
record = ciphertext || tag          (ciphertext has the plaintext's length; tag is 16 bytes)
```

### 3.1 Header

| Offset | Size | Field | Value |
|---:|---:|---|---|
| 0 | 4 | magic | ASCII `LGNR` (`4c 47 4e 52`) |
| 4 | 1 | format version | `1` |
| 5 | 1 | algorithm suite | `1` = AES-256-GCM with HKDF-SHA256 |
| 6 | 4 | chunk size `C` | plaintext bytes per non-final chunk, uint32 |
| 10 | 16 | key id | key id of the master key (section 2) |
| 26 | 32 | file salt | random, fresh for every file |
| 58 | 7 | nonce prefix | random, fresh for every file |
| 65 | 32 | key commitment | section 4 |

The first 65 bytes, `header[0, 65)`, are the **authenticated header prefix**.

`C` MUST be between 65 536 (64 KiB) and 67 108 864 (64 MiB) inclusive. The
default is 4 194 304 (4 MiB). A reader MUST reject any other value before
allocating chunk buffers.

### 3.2 Chunking

The plaintext is split into chunks:

- Every **non-final** chunk holds exactly `C` plaintext bytes.
- There is exactly one **final** chunk, and it is the last one. It holds
  between 0 and `C - 1` plaintext bytes.

So a plaintext of `L` bytes is encrypted as `floor(L / C)` non-final chunks
followed by one final chunk of `L mod C` bytes. In particular:

- an empty plaintext is a single final chunk of 0 bytes;
- a plaintext whose length is an exact, non-zero multiple of `C` ends with an
  **extra empty final chunk** (0 plaintext bytes, a 16-byte record holding
  only the tag).

The encrypted file is exactly `97 + L + 16 * (floor(L / C) + 1)` bytes long.

Because a full-size record (`C + 16` bytes) is always non-final and a final
record is always shorter, a streaming reader can tell whether a record is
final from that record's own length. It reads up to `C + 16` bytes; if it
gets all of them the record is non-final, and if the stream ends first the
record is final. It never needs to look past the current record or to know the
total length. A writer likewise needs no look-ahead: it reads up to `C` bytes,
and a short read (end of input) is the final chunk.

Records have no length prefix.

### 3.3 Chunk nonces

The nonce of chunk number `i` (counting from 0) is 12 bytes:

```
nonce_i = nonce_prefix (7 bytes) || uint32(i) (4 bytes) || final_flag (1 byte)
final_flag = 0x01 for the final chunk, 0x00 for every other chunk
```

`i` MUST NOT exceed `2^32 - 1`, so a file has at most `2^32` chunks. A writer
that would need more MUST fail; a reader that meets more MUST fail.

## 4. Key derivation and key commitment

For each file, with master key `K`:

```
info = "Laganor backup v1" || header[0, 65)                (17 + 65 = 82 bytes)
okm  = HKDF-SHA256(ikm = K, salt = file salt, info = info, L = 64)
content_key = okm[0, 32)
commitment  = okm[32, 64)
```

The header's key commitment field is `commitment`. Each chunk is
`AES-256-GCM-Encrypt(content_key, nonce_i, plaintext_i, aad = empty)`; the
record is the ciphertext followed by the 16-byte tag.

Because `info` contains every header byte before the commitment, changing any
header field changes both the content key and the expected commitment.

## 5. Encryption

1. Generate a 32-byte file salt and a 7-byte nonce prefix with a CSPRNG.
2. Build `header[0, 65)`, derive `okm`, and write the header with the
   commitment.
3. Repeat: read up to `C` plaintext bytes. If `C` bytes were read, emit a
   non-final record; otherwise emit the final record and stop. Increment the
   chunk number after every record; fail if a record would need chunk number
   `2^32`.

## 6. Decryption

A conforming reader processes a file in this order and stops at the first
failure. The failure kinds are listed in section 7.

1. Read up to 97 bytes.
   - If the bytes read are not a prefix of `LGNR`: **unsupported format**.
   - If fewer than 5 bytes were read: **truncated**.
   - If the version is not 1: **unsupported format**.
   - If fewer than 6 bytes were read: **truncated**.
   - If the suite is not 1: **unsupported format**.
   - If fewer than 97 bytes were read: **truncated**.
   - If `C` is outside 64 KiB .. 64 MiB: **unsupported format**.
2. Select the master key whose key id equals the header's key id. If the reader
   has no such key: **unknown key** (report the key id).
3. Derive `okm` and compare `okm[32, 64)` with the header commitment in
   constant time. On mismatch: if the key in use has the header's key id, the
   header was altered: **corrupted**; otherwise the caller supplied a different
   key: **wrong key**. No chunk is processed before this check passes.
4. For `i = 0, 1, ...`: read up to `C + 16` bytes.
   - Fewer than 16 bytes: **truncated** (this includes a file that ends exactly
     at a chunk boundary without its final chunk).
   - `i` equal to `2^32`: **corrupted**.
   - The record is final if and only if fewer than `C + 16` bytes were read.
   - Decrypt and verify with `nonce_i`. On tag failure: **corrupted**.
   - Only after the tag has verified, output the chunk's plaintext.
   - Stop after the final record.
5. If any byte follows the final record: **corrupted**.

A decryptor that streams its output emits every verified chunk before it
reads the next one. A failure in a later chunk therefore leaves a prefix of
authentic plaintext behind; it never leaves unauthenticated plaintext. A
consumer MUST treat the whole output as invalid unless decryption completed,
and SHOULD delete it (Laganor's restore service does; `laganor decrypt`
(section 12) and the reference script write to a temporary file that is
renamed only on success).

## 7. Failure kinds

| Kind | Laganor code | Meaning |
|---|---|---|
| unsupported format | `core.encryption-unsupported-format` | not a Laganor file, unknown version or suite, or chunk size out of range |
| truncated | `core.encryption-truncated` | the data ends inside the header, or where a record must start, or with fewer than 16 bytes of a record |
| unknown key | `core.encryption-unknown-key` | no key with the header's key id is available (the exception carries the key id) |
| wrong key | `core.encryption-wrong-key` | an explicitly supplied key does not match the file (commitment mismatch and different key id) |
| corrupted | `core.encryption-corrupted` | header authentication failed under the named key, a chunk failed authentication, too many chunks, or data after the final chunk |

Laganor also uses `core.encryption-no-active-key` (encrypting with an empty
keyring) and `core.encryption-plaintext-too-large` (more than `2^32` chunks).
The restore service maps the decryption kinds to `core.decryption-wrong-key`,
`core.decryption-unknown-key`, `core.backup-corrupted`, `core.backup-truncated`
and `core.backup-format-unsupported`; any other failure is
`core.decryption-failed`.

Truncation is always detected, but it is reported as **truncated** only when it
is structurally visible. A file cut inside a record at 16 or more bytes looks
like a shorter final record and fails authentication, so it is reported as
**corrupted**. GCM cannot distinguish the two cases.

## 8. Key escrow format, version 1

An escrow document is UTF-8 JSON text holding one master key encrypted under
a passphrase. It is an object with exactly these members (no others, no
duplicates):

| Member | JSON type | Value |
|---|---|---|
| `format` | string | `laganor-key-escrow` |
| `version` | number | `1` |
| `keyId` | string | key id, 32 hexadecimal digits (the grouped form is also accepted) |
| `kdf` | string | `pbkdf2-hmac-sha256` |
| `iterations` | number | PBKDF2 iteration count, 100 000 .. 10 000 000; Laganor writes 600 000 by default |
| `salt` | string | 16 bytes, 32 hexadecimal digits |
| `nonce` | string | 12 bytes, 24 hexadecimal digits |
| `ciphertext` | string | 48 bytes, 96 hexadecimal digits: the encrypted 32-byte key followed by the 16-byte tag |

Laganor writes lower-case hexadecimal, two-space indentation, LF line endings
and a trailing newline; readers MUST NOT depend on that layout.

### 8.1 Passphrase

The passphrase is normalized to Unicode NFC and encoded as UTF-8. On export it
MUST contain at least 12 Unicode scalar values after normalization. Import
does not enforce a minimum.

### 8.2 Encryption

```
kek = PBKDF2-HMAC-SHA256(password = UTF-8(NFC(passphrase)), salt, iterations, dkLen = 32)
aad = u8(18) || "laganor-key-escrow" || uint32(1) || key_id (16 bytes)
   || u8(18) || "pbkdf2-hmac-sha256" || uint32(iterations) || salt (16) || nonce (12)
ciphertext || tag = AES-256-GCM-Encrypt(kek, nonce, master_key, aad)
```

`aad` is 90 bytes. It is built from the parsed values, not from the JSON text,
so every non-secret field is authenticated regardless of formatting.

### 8.3 Import

1. Parse the JSON. If `format` is missing or different: **malformed**.
2. If `version` is not 1: **unsupported version** (checked before the other
   members, so later versions may change them).
3. Check the exact member set, types, lengths, `kdf` and the iteration range:
   otherwise **malformed**.
4. Derive `kek`, build `aad`, decrypt. Tag failure: **wrong passphrase** (this
   also covers an altered document; GCM cannot tell them apart).
5. Compute the key id of the decrypted key. If it differs from `keyId`: **key
   id mismatch**.

Laganor's codes: `core.key-escrow-passphrase-too-short`,
`core.key-escrow-malformed`, `core.key-escrow-unsupported-version`,
`core.key-escrow-wrong-passphrase`, `core.key-escrow-key-id-mismatch`.

## 9. Keyring serialization, version 1

Laganor keeps its master keys in one secret named `backup-keyring` in its
secret store. The secret's bytes are UTF-8 JSON:

```json
{"format":"laganor-keyring","version":1,"keys":[
  {"id":"<32 hex digits>","createdUtc":"2026-12-01T08:30:00+00:00","state":"active","key":"<base64 of 32 bytes>"}
]}
```

- `keys` is in creation order. `state` is `active` or `retired`. A non-empty
  keyring has exactly one `active` key.
- `createdUtc` is ISO 8601 with a zero offset. For a key imported from escrow
  it is the import time, because escrow documents carry no creation time.
- `key` is standard base64 with padding. `id` MUST equal the key id derived
  from `key`.
- A reader rejects unknown members, duplicate members, duplicate ids, wrong
  lengths and a non-zero offset as malformed (`core.keyring-malformed`), and
  any `version` other than 1 as `core.keyring-unsupported-version`.

The protection of this secret at rest is the job of the secret store, not of
this serialization; see [secret-vault.md](secret-vault.md).

## 10. Security rationale

**Per-file keys.** Every file gets a fresh 256-bit salt, so every file has its
own content key. Chunks cannot be moved between files encrypted under the same
master key, because they fail authentication under the other file's key. The
number of GCM invocations under one content key is bounded by the chunk limit
of one file, independent of how many files a master key protects.

**Nonce uniqueness.** Within one file the nonce is unique because the chunk
counter is unique, and the final flag is set only on the last chunk. Across
files nonces may repeat, but under different content keys, which is harmless.
Two files share a content key only if they share master key, salt and the
whole authenticated header prefix; with 256-bit random salts that has
probability about `2^-256` per pair. The random nonce prefix adds 56 more
bits of separation and costs nothing.

**Key commitment.** AES-GCM is not key-committing: a ciphertext can be built
that authenticates under two different keys. The 32-byte commitment, derived
with the content key from the same HKDF output, binds the file to one master
key and one header. It is checked before any chunk is decrypted, so a wrong or
substituted key is rejected without decrypting anything, and the header is
authenticated even though chunks have no associated data.

**Order, truncation and extension.** The counter in the nonce fixes each
chunk's position, so reordering, duplicating or dropping chunks fails. The
final flag marks the end: removing chunks from the end leaves no record
authenticated as final, and the reader also rejects any byte after the final
record. Because a plaintext that fills its last chunk exactly gets an extra
empty final chunk, the end of the stream is always explicit.

**Limits.** At most `2^32` chunks per file: 256 TiB at the minimum chunk size,
16 PiB at the default and 256 PiB at the maximum. One chunk is at most 64 MiB,
far below GCM's per-message limit of about 64 GiB.

**What the format does not hide.** The plaintext length (up to the tag
overhead), the chunk size, and the key id are visible. The key id lets an
observer see which files share a master key. The format provides
confidentiality and integrity against anyone without the master key; it does
not stop someone who can delete files from deleting them, nor someone holding
an older valid file from substituting it for a newer one.

**Escrow.** PBKDF2-HMAC-SHA256 with at least 100 000 (by default 600 000)
iterations is the strongest password hash available in the .NET base class
library; it is not memory-hard, so the passphrase must carry the security. The
12-character minimum is a floor, not a recommendation. The iteration count and
every other non-secret field are authenticated as associated data, so an
attacker cannot lower the iteration count of an existing document.

## 11. Test vectors

All vectors use:

```
master key   000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f
key id       032f97650206c1e3518d98f184f4e33d   (032f-9765-0206-c1e3-518d-98f1-84f4-e33d)
file salt    202122232425262728292a2b2c2d2e2f303132333435363738393a3b3c3d3e3f
nonce prefix 40414243444546
```

The vectors deliberately reuse one salt and nonce prefix so that they are
reproducible; a real writer never does. Vectors 2 and 3 therefore share their
first two records, and their final chunks share a nonce under the same key,
which would be a fatal mistake outside test vectors.

### Vector 1: empty plaintext, chunk size 65 536

```
plaintext    (empty)
info         4c6167616e6f72206261636b75702076314c474e52010100010000032f97650206c1e3518d98f184f4e33d
             202122232425262728292a2b2c2d2e2f303132333435363738393a3b3c3d3e3f40414243444546
content key  53e4132ba49680ecf0b20c7a7231e827173b578e1d5beb6ed8d5dadda299c931
commitment   f94312a67cec05e097597497b23b9433ea7dc8e138ae8187d0002ff251b3dbd6
chunk 0      nonce 404142434445460000000001 (final), ciphertext empty, tag 9e9bd14be996779df80707ea8f4ac85a
file (113 bytes)
4c474e52010100010000032f97650206c1e3518d98f184f4e33d202122232425262728292a2b2c2d2e2f303132333435363738393a3b3c3d3e3f
40414243444546f94312a67cec05e097597497b23b9433ea7dc8e138ae8187d0002ff251b3dbd69e9bd14be996779df80707ea8f4ac85a
```

### Vector 2: three chunks with the test-only chunk size 16

The chunk size 16 is below the 64 KiB minimum. A conforming production reader
rejects this file as **unsupported format**; it exists only so that a
multi-chunk vector fits on a page. Implementations need a test-only way to
accept it.

```
plaintext    000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f2021222324252627  (40 bytes)
content key  baf54bae66ab9911c58afd8501fd99c1f8f60717c948503b2ea7cd4894252a50
commitment   7f65e348d57ee358da6f0d4942b3a2ffedb1e33b34fd14ac4948b3b855c14da2
chunk 0      nonce 404142434445460000000000, ciphertext a59cbdc933939f55d160667a485d5edd, tag 829136b5b4b29ce6b11702d3759fbc22
chunk 1      nonce 404142434445460000000100, ciphertext 7b59a76d6957b9110aba992337a7138b, tag 0119a9ab4c832b19d439cf1313b1840e
chunk 2      nonce 404142434445460000000201 (final), ciphertext fd28252b1c4043a7, tag 2302c64d579815c449d4f66b7670a024
file (185 bytes)
4c474e52010100000010032f97650206c1e3518d98f184f4e33d202122232425262728292a2b2c2d2e2f303132333435363738393a3b3c3d3e3f
404142434445467f65e348d57ee358da6f0d4942b3a2ffedb1e33b34fd14ac4948b3b855c14da2a59cbdc933939f55d160667a485d5edd8291
36b5b4b29ce6b11702d3759fbc227b59a76d6957b9110aba992337a7138b0119a9ab4c832b19d439cf1313b1840efd28252b1c4043a72302c6
4d579815c449d4f66b7670a024
```

### Vector 3: exact multiple of the chunk size (test-only chunk size 16)

```
plaintext    000102030405060708090a0b0c0d0e0f101112131415161718191a1b1c1d1e1f  (32 bytes)
chunk 0, 1   as in vector 2
chunk 2      nonce 404142434445460000000201 (final), ciphertext empty, tag c021c906a5724070bb36e9da85072a45
file (177 bytes)
4c474e52010100000010032f97650206c1e3518d98f184f4e33d202122232425262728292a2b2c2d2e2f303132333435363738393a3b3c3d3e3f
404142434445467f65e348d57ee358da6f0d4942b3a2ffedb1e33b34fd14ac4948b3b855c14da2a59cbdc933939f55d160667a485d5edd8291
36b5b4b29ce6b11702d3759fbc227b59a76d6957b9110aba992337a7138b0119a9ab4c832b19d439cf1313b1840ec021c906a5724070bb36e9
da85072a45
```

### Vector 4: production chunk size 65 536, 200 000 bytes

```
plaintext         byte i = i mod 251, for i = 0 .. 199 999
plaintext SHA-256 e24bc62381f1224fbbb74688663f8f9743b9680b193edd666835e97b06e730eb
header            4c474e52010100010000032f97650206c1e3518d98f184f4e33d202122232425262728292a2b2c2d2e2f
                  303132333435363738393a3b3c3d3e3f40414243444546f94312a67cec05e097597497b23b9433ea7dc8e1
                  38ae8187d0002ff251b3dbd6
file length       200 161 bytes (3 full chunks, final chunk of 3 392 bytes)
file SHA-256      357622e1dd292315d51b115c225da59cca4e67cf80ddc9dbf21e1e5c8963c8a7
last 32 bytes     7ceb578a1a03fdc81067ecf91c8689521787b741fcff97d2854112fd4fd6bd65
```

The header equals vector 1's because both use chunk size 65 536.

### Vector 5: key escrow

```
master key   as above
passphrase   correct horse battery staple
iterations   100000
salt         505152535455565758595a5b5c5d5e5f
nonce        606162636465666768696a6b
kek          fb9a596cdd4edbb53c6026263ffcfd9b30f1df459c22b272fbf918efc3ccf413
aad          126c6167616e6f722d6b65792d657363726f7700000001032f97650206c1e3518d98f184f4e33d1270626b6466
             322d686d61632d736861323536000186a0505152535455565758595a5b5c5d5e5f606162636465666768696a6b
ciphertext   2859e74717d1d9fa2b1d00b6fe40ecb689db26403cf073d3cb84da46d2ca44b9ca265be6eba8e948a33ef461e999661e
```

Document as Laganor writes it:

```json
{
  "format": "laganor-key-escrow",
  "version": 1,
  "keyId": "032f97650206c1e3518d98f184f4e33d",
  "kdf": "pbkdf2-hmac-sha256",
  "iterations": 100000,
  "salt": "505152535455565758595a5b5c5d5e5f",
  "nonce": "606162636465666768696a6b",
  "ciphertext": "2859e74717d1d9fa2b1d00b6fe40ecb689db26403cf073d3cb84da46d2ca44b9ca265be6eba8e948a33ef461e999661e"
}
```

Hexadecimal strings shown on several lines are one continuous string.

## 12. Offline decryption with `laganor decrypt`

The command-line tool decrypts one file with nothing but the file and its key:
no server, secret vault or catalog is involved.

```
laganor inspect --in <file.enc>
laganor decrypt --in <file.enc> --out <file> --escrow <escrow.json> [--passphrase-file <file>] [--force]
laganor decrypt --in <file.enc> --out <file> --key-hex-file <file> [--force]
```

- `inspect` prints the header facts (format version, algorithm suite, key id,
  chunk size) and needs no key. `decrypt` prints the same facts first.
- Backup manifests (`manifest.json.enc`, [manifest-format.md](manifest-format.md))
  are ordinary format version 1 files, so the same command decrypts them.
- The key comes from an escrow document (section 8) or from a file holding the
  master key as 64 hexadecimal digits (surrounding whitespace is ignored). The
  escrow passphrase is read from the console without echo, from standard input
  when it is redirected, or from `--passphrase-file` (the whole file; one
  trailing line break is ignored).
- Keys and passphrases are never accepted as command-line values. `--key`,
  `--key-hex`, `--passphrase` and `--password` are rejected without echoing
  their value, and so is any unexpected positional argument.
- Before asking for a passphrase, the tool compares the escrow document's key
  id with the file's key id and stops with "wrong key" if they differ.
- The plaintext is written to a hidden temporary file next to the output
  (`.<name>.laganor-<hex>.partial`), flushed, and renamed to the output only
  after the whole file has been authenticated; on any failure it is deleted. An
  existing output is never replaced unless `--force` is given, and a failed run
  leaves an existing output untouched even with `--force`.
- When the stored name ends in `.zst.enc` (a part Laganor compressed, see
  [manifest-format.md](manifest-format.md)), the decrypted zstd frame is
  decompressed into `--out`, unless `--out` itself ends in `.zst`, which keeps
  it compressed. A frame that cannot be decompressed exits with code 5.
- `--lang en|tr` (or `LAGANOR_LANG`) selects the language of the output;
  otherwise the operating system's language is used, with English as fallback.

Exit codes:

| Code | Meaning |
|---:|---|
| 0 | success |
| 1 | unexpected error |
| 2 | usage error |
| 3 | wrong key: the supplied key or escrow document does not belong to this file |
| 5 | corrupted (section 7) |
| 6 | truncated (section 7) |
| 7 | unknown or unsupported format (section 7) |
| 8 | wrong escrow passphrase, or altered escrow document |
| 9 | invalid key material: malformed or unsupported escrow document, escrow key id mismatch, malformed key file, unreadable passphrase file |
| 10 | a file could not be read or written |
| 11 | the output file already exists and `--force` was not given |
| 130 | interrupted (Ctrl+C) |

Codes 2, 3 and 5 to 7 match the reference script. Code 4 ("unknown key") is
not used: the key is always supplied explicitly, so a key that does not match
is a wrong key.
