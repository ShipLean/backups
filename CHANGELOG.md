# Changelog

## 0.1.0-preview.1

The first preview: the backup engine of ShipLean as a package.

- Scheduled and manual backups of a Postgres or SQLite database, small folders and the app's files.
- Encrypted in the `SLBK1` format, to S3-compatible storage or a folder.
- The restore commands `decrypt-backup` and `restore-blobs`.
- `ShipLean.Backups.Testing`, with contract tests and in-memory doubles.

What differs from backups as ShipLean made them before:

- A run whose database was uploaded counts towards the number of backups to keep, even when copying the files then failed.
- The newest complete backup is always kept on top of that number, so nights of failures can't push it out.
