# ShipLean.Backups

Scheduled, encrypted backups for self-hosted .NET 10 apps: a Postgres or SQLite database and the app's files, sent to S3-compatible storage or a local folder, with commands to restore them. It is the backup engine of [ShipLean](https://github.com/ShipLean/ShipLean), taken out so that other apps can use it.

**Not ready to use yet.** The contracts and the registration entry point are in place; the engine behind them is being moved over.

| Package | What it holds |
|---|---|
| `ShipLean.Backups` | The engine |
| `ShipLean.Backups.Testing` | NUnit tests and in-memory doubles to run against your own run store and file source |

To work on this repository, see [AGENTS.md](AGENTS.md). Licensed under [MIT](LICENSE).
