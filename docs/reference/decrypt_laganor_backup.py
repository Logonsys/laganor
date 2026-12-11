#!/usr/bin/env python3
"""Standalone reference decryptor for "Laganor encrypted backup, format version 1".

This script is an independent implementation of docs/encryption-format.md. It
does not share code with Laganor and needs only Python 3.9+ and the
`cryptography` package (pip install cryptography).

Usage:
  decrypt_laganor_backup.py INPUT OUTPUT --key-hex HEX
  decrypt_laganor_backup.py INPUT OUTPUT --escrow FILE [--passphrase-env NAME]

The plaintext is written to OUTPUT only after the whole file has been
authenticated: it is streamed into a temporary file next to OUTPUT, which is
renamed on success and deleted on any failure. Exit codes: 0 success,
2 usage, 3 wrong key, 4 unknown key, 5 corrupted, 6 truncated,
7 unsupported format, 8 escrow failure.
"""

import argparse
import getpass
import hmac
import json
import os
import struct
import sys
import tempfile
import unicodedata

from cryptography.exceptions import InvalidTag
from cryptography.hazmat.primitives import hashes
from cryptography.hazmat.primitives.ciphers.aead import AESGCM
from cryptography.hazmat.primitives.kdf.hkdf import HKDF
from cryptography.hazmat.primitives.kdf.pbkdf2 import PBKDF2HMAC

MAGIC = b"LGNR"
VERSION = 1
SUITE = 1
HEADER_SIZE = 97
AUTHENTICATED_LENGTH = 65
TAG_SIZE = 16
MIN_CHUNK = 64 * 1024
MAX_CHUNK = 64 * 1024 * 1024
MAX_CHUNKS = 1 << 32
KEY_ID_INFO = b"Laganor key id v1"
FILE_KEY_INFO = b"Laganor backup v1"

ESCROW_FORMAT = "laganor-key-escrow"
ESCROW_KDF = "pbkdf2-hmac-sha256"
ESCROW_FIELDS = ["format", "version", "keyId", "kdf", "iterations", "salt", "nonce", "ciphertext"]
ESCROW_MIN_ITERATIONS = 100_000
ESCROW_MAX_ITERATIONS = 10_000_000

EXIT_CODES = {
    "usage": 2,
    "wrong-key": 3,
    "unknown-key": 4,
    "corrupted": 5,
    "truncated": 6,
    "unsupported-format": 7,
    "escrow": 8,
}


class Failure(Exception):
    def __init__(self, kind, message):
        super().__init__(message)
        self.kind = kind


def hkdf(ikm, salt, info, length):
    return HKDF(algorithm=hashes.SHA256(), length=length, salt=salt, info=info).derive(ikm)


def key_id(master_key):
    return hkdf(master_key, None, KEY_ID_INFO, 16)


def display_key_id(raw):
    text = raw.hex()
    return "-".join(text[i:i + 4] for i in range(0, len(text), 4))


def read_full(stream, size):
    data = bytearray()
    while len(data) < size:
        piece = stream.read(size - len(data))
        if not piece:
            break
        data += piece
    return bytes(data)


def parse_header(data):
    if not MAGIC.startswith(data[:4]):
        raise Failure("unsupported-format", "not a Laganor encrypted backup")
    if len(data) <= 4:
        raise Failure("truncated", "the file ends inside its header")
    if data[4] != VERSION:
        raise Failure("unsupported-format", "format version %d is not supported" % data[4])
    if len(data) <= 5:
        raise Failure("truncated", "the file ends inside its header")
    if data[5] != SUITE:
        raise Failure("unsupported-format", "algorithm suite %d is not supported" % data[5])
    if len(data) < HEADER_SIZE:
        raise Failure("truncated", "the file ends inside its header")
    (chunk_size,) = struct.unpack(">I", data[6:10])
    if not MIN_CHUNK <= chunk_size <= MAX_CHUNK:
        raise Failure("unsupported-format", "chunk size %d is outside the supported range" % chunk_size)
    return {
        "bytes": data,
        "chunk_size": chunk_size,
        "key_id": data[10:26],
        "salt": data[26:58],
        "nonce_prefix": data[58:65],
        "commitment": data[65:97],
    }


def decrypt_stream(source, destination, master_key):
    header = parse_header(read_full(source, HEADER_SIZE))
    okm = hkdf(master_key, header["salt"], FILE_KEY_INFO + header["bytes"][:AUTHENTICATED_LENGTH], 64)
    if not hmac.compare_digest(okm[32:], header["commitment"]):
        if key_id(master_key) == header["key_id"]:
            raise Failure("corrupted", "the header failed authentication")
        raise Failure("wrong-key", "the file was made with key %s" % display_key_id(header["key_id"]))
    aead = AESGCM(okm[:32])
    record_size = header["chunk_size"] + TAG_SIZE
    counter = 0
    while True:
        record = read_full(source, record_size)
        if len(record) < TAG_SIZE:
            raise Failure("truncated", "the file ends before its final chunk (chunk %d)" % counter)
        if counter >= MAX_CHUNKS:
            raise Failure("corrupted", "too many chunks")
        final = len(record) < record_size
        nonce = header["nonce_prefix"] + struct.pack(">I", counter) + (b"\x01" if final else b"\x00")
        try:
            plaintext = aead.decrypt(nonce, record, None)
        except InvalidTag:
            raise Failure("corrupted", "chunk %d failed authentication" % counter) from None
        destination.write(plaintext)
        if final:
            break
        counter += 1
    if source.read(1):
        raise Failure("corrupted", "data after the final chunk")
    return header


def escrow_aad(raw_key_id, iterations, salt, nonce):
    fmt = ESCROW_FORMAT.encode("ascii")
    kdf = ESCROW_KDF.encode("ascii")
    return (bytes([len(fmt)]) + fmt + struct.pack(">I", 1) + raw_key_id
            + bytes([len(kdf)]) + kdf + struct.pack(">I", iterations) + salt + nonce)


def parse_hex(value, length):
    if not isinstance(value, str) or len(value) != 2 * length:
        raise Failure("escrow", "the escrow document is malformed")
    try:
        return bytes.fromhex(value)
    except ValueError:
        raise Failure("escrow", "the escrow document is malformed") from None


def import_escrow(text, passphrase):
    try:
        document = json.loads(text, object_pairs_hook=lambda pairs: pairs)
    except ValueError:
        raise Failure("escrow", "the escrow document is not valid JSON") from None
    if not isinstance(document, list):
        raise Failure("escrow", "the escrow document is malformed")
    names = [name for name, _ in document]
    fields = dict(document)
    if fields.get("format") != ESCROW_FORMAT:
        raise Failure("escrow", "not a Laganor key escrow document")
    if type(fields.get("version")) is not int or fields["version"] != 1:
        raise Failure("escrow", "escrow version %r is not supported" % fields.get("version"))
    if sorted(names) != sorted(ESCROW_FIELDS) or fields["kdf"] != ESCROW_KDF:
        raise Failure("escrow", "the escrow document is malformed")
    iterations = fields["iterations"]
    if not isinstance(iterations, int) or isinstance(iterations, bool) \
            or not ESCROW_MIN_ITERATIONS <= iterations <= ESCROW_MAX_ITERATIONS:
        raise Failure("escrow", "the escrow document is malformed")
    key_id_text = fields["keyId"].replace("-", "") if isinstance(fields["keyId"], str) else None
    raw_key_id = parse_hex(key_id_text, 16)
    salt = parse_hex(fields["salt"], 16)
    nonce = parse_hex(fields["nonce"], 12)
    sealed = parse_hex(fields["ciphertext"], 48)
    password = unicodedata.normalize("NFC", passphrase).encode("utf-8")
    kek = PBKDF2HMAC(algorithm=hashes.SHA256(), length=32, salt=salt, iterations=iterations).derive(password)
    try:
        master_key = AESGCM(kek).decrypt(nonce, sealed, escrow_aad(raw_key_id, iterations, salt, nonce))
    except InvalidTag:
        raise Failure("escrow", "wrong passphrase or altered escrow document") from None
    if key_id(master_key) != raw_key_id:
        raise Failure("escrow", "the escrowed key does not match its stated key id")
    return master_key


def main(argv):
    parser = argparse.ArgumentParser(description="Decrypt a Laganor encrypted backup (format version 1).")
    parser.add_argument("input")
    parser.add_argument("output")
    source = parser.add_mutually_exclusive_group(required=True)
    source.add_argument("--key-hex", help="the 32-byte master key as 64 hexadecimal digits")
    source.add_argument("--escrow", help="a key escrow document")
    parser.add_argument("--passphrase-env", help="read the escrow passphrase from this environment variable")
    args = parser.parse_args(argv)

    try:
        if args.key_hex is not None:
            try:
                master_key = bytes.fromhex(args.key_hex)
            except ValueError:
                master_key = b""
            if len(master_key) != 32:
                raise Failure("usage", "the key must be 64 hexadecimal digits")
        else:
            with open(args.escrow, "r", encoding="utf-8") as handle:
                text = handle.read()
            if args.passphrase_env:
                passphrase = os.environ.get(args.passphrase_env)
                if passphrase is None:
                    raise Failure("usage", "environment variable %s is not set" % args.passphrase_env)
            else:
                passphrase = getpass.getpass("Escrow passphrase: ")
            master_key = import_escrow(text, passphrase)

        output_dir = os.path.dirname(os.path.abspath(args.output))
        handle, temporary = tempfile.mkstemp(prefix=".laganor-", suffix=".partial", dir=output_dir)
        try:
            with open(args.input, "rb") as source_file, os.fdopen(handle, "wb") as destination:
                header = decrypt_stream(source_file, destination, master_key)
            os.replace(temporary, args.output)
        except BaseException:
            try:
                os.remove(temporary)
            except OSError:
                pass
            raise
    except Failure as failure:
        print("error (%s): %s" % (failure.kind, failure), file=sys.stderr)
        return EXIT_CODES[failure.kind]

    print("decrypted with key %s, chunk size %d" % (display_key_id(header["key_id"]), header["chunk_size"]))
    return 0


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))
