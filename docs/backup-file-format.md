# Backup file format

This page is enough to restore without the package: which objects there are, which passphrase opens each, how to decrypt them (`SLBK1`) and what is inside.

Everything uploaded to a backup destination is encrypted with the backup passphrase in the `SLBK1` format: the
database copy (`database/….dump.slbk`, whose plaintext is `pg_dump` custom format, or `….sqlite.slbk`), the run's
archive where the run writes one (`database/….tar.slbk`) and each copied file (`attachments/g<gen>/<key>.slbk`, or
`versioned/g<gen>/<version>/<key>.slbk`; the plaintext is one file envelope). The package's tests include `Slbk1Spec`,
a reader and writer built from this page alone.

## Object names

```
<prefix>database/<product>-<yyyyMMddTHHmmssZ>-<id8>-g<n>.<ext>.slbk
<prefix>attachments/g<n>/<key>.slbk
<prefix>versioned/g<n>/<version>/<key>.slbk
```

`<prefix>` is empty or ends in `/`; a folder destination has none. `<product>` is the app's short name. The time is UTC, `<id8>` is 8 hexadecimal digits and `<ext>` is `dump`, `sqlite` or `tar`. A `<key>` is a relative path and can hold `/`. A `<version>` is 1 to 32 letters and digits; of two versions of a key, the one that sorts later (by character code) is newer.

`g<n>` is the passphrase generation: a number from the app that goes up with each new passphrase. It says which passphrase opens the object.

## The encryption: SLBK1

All integers are unsigned and big-endian.

### Header (36 bytes)

| Offset | Size | Field | Value |
|---|---|---|---|
| 0 | 4 | magic | ASCII `SLBK` |
| 4 | 1 | version | `0x01` |
| 5 | 1 | key derivation | `0x01` = PBKDF2-HMAC-SHA256 |
| 6 | 4 | iterations | written as 600,000 |
| 10 | 16 | salt | random per file |
| 26 | 8 | nonce prefix | random per file |
| 34 | 2 | reserved | `0x00 0x00` |

A reader refuses the file, before deriving any key, when the magic, version or key derivation differ, when either
reserved byte is not zero, or when the iterations are below 600,000 or above 2,000,000 (checked in that order).

### Key

`key = PBKDF2-HMAC-SHA256(password = UTF-8 bytes of the passphrase, salt, iterations, 32 bytes)`. The passphrase is
used exactly as given: no Unicode normalisation and no trimming, so a reader that takes it from a line of input strips
the line ending and nothing else. The cipher is
AES-256-GCM with a 12-byte nonce and a 16-byte tag.

### Records

The header is followed by one or more records. Record `i` (counting from 0) is:

| Size | Field |
|---|---|
| 1 | flags: `0x01` = final, `0x00` = not final; no other bit may be set |
| 4 | plaintext length `n`, at most 1,048,576 (1 MiB) |
| `n` | ciphertext |
| 16 | GCM tag |

- **Nonce** (12 bytes): the header's nonce prefix (8), then `i` as uint32 (4).
- **AAD** (41 bytes): the whole 36-byte header, then `i` as uint32 (4), then the flags byte (1).

So a record cannot be moved, dropped, repeated, re-flagged or put under another header without its tag failing.

The writer buffers plaintext until it has a full 1 MiB record, writes that record (not final) as soon as it fills,
and on close writes what is left as the final record. The final record can be empty: an empty input, or an input that
is an exact multiple of 1 MiB, ends with a final record of length 0. The file length is therefore
`36 + Σ (5 + n + 16)`.

A reader refuses:

- a record whose tag does not verify (a wrong passphrase fails on record 0, before any plaintext is released);
- a length over 1 MiB, from the record header, before reading or allocating for the body;
- unknown flag bits;
- a stream that ends before a final record (cut off), including one that ends inside a record;
- any byte after the final record;
- a record index past 2³² − 1 (the writer refuses to write one too).

### Releasing plaintext

A record's plaintext is written out only after its tag verifies, but earlier records have been written out by then.
So a reader that fails part-way has written a prefix of the plaintext. Callers decrypt into a temporary file and use
it only once decryption has returned without error (by writing to a temporary name and renaming it on success, for
example).

Memory use is about 2 MiB (one plaintext record and one sealed record) at any file size, for both writing and reading.

### Decrypting by hand

Any language with PBKDF2 and AES-GCM can read a backup by following this page: read the header, check it, derive the
key, then for each record build the nonce and AAD and decrypt.

## Inside a database backup

- `.dump.slbk`: a `pg_dump` custom-format file. Restore it with `pg_restore`.
- `.sqlite.slbk`: a SQLite database file.
- `.tar.slbk`: a run's archive, below.

## Inside a file copy

Each object under `attachments/` or `versioned/` decrypts to one file envelope:

1. The 8 bytes `SLBLOB1` followed by a line feed (`0x0A`).
2. One line of JSON in UTF-8, ended by a line feed, at most 4,096 bytes without it: `{"key":"...","contentType":"..."}`, plus `"version":"..."` for a file from a versioned source. JSON escapes apply, so a character may be written as `\u00e9`.
3. The file's bytes, up to the end of the plaintext. There is no length field.

Take the key from the JSON, not from the object name. Check it before writing a file with it: a key is relative, uses `/`, and has no empty, `.` or `..` part and no backslash or NUL.

## Inside a run's archive

A tar file in PAX format. Its entries are regular files only:

| Name | What it is |
|---|---|
| `database.<ext>` | The database copy, `ext` being `dump` or `sqlite` |
| `folders/<name>/<relative path>` | A folder the app adds, such as a key ring |
| `files/<key>` | A file, when the app puts its files in the archive. Its content type is in the PAX extended attribute `BACKUP.contentType` |

Folder names and keys follow the path rule above. Unpack it with `tar -xf`, which may warn that it ignores `BACKUP.contentType`.
