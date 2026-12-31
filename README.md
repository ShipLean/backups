# ShipLean.Backups

[![ci](https://github.com/ShipLean/backups/actions/workflows/ci.yml/badge.svg)](https://github.com/ShipLean/backups/actions/workflows/ci.yml)

Scheduled, encrypted backups for self-hosted .NET 10 apps. It is the backup engine of [ShipLean](https://github.com/ShipLean/ShipLean), made into a package so that other apps can use it.

What it does:

- Copies a Postgres database (with `pg_dump`) or a SQLite database while the app runs.
- Copies the app's files, one object per file or in one archive with the database, and small folders such as a key ring.
- Encrypts everything with a passphrase before it leaves the server.
- Writes to S3-compatible storage or to a folder, on a cron schedule or on request, and keeps the newest N backups.
- Gives your app's own image the commands `decrypt-backup` and `restore-blobs`.

What it doesn't do:

- No settings page, and no tables. Your app stores its settings and its run log and hands them to the package.
- No one-click restore. A person restores with the commands, `pg_restore` and your restore guide.
- No point-in-time recovery. A backup holds the database as it was when the run copied it.
- It doesn't back up environment variables, compose files or logs.
- It keeps the newest version of each file, not its history.

## Install

```sh
dotnet add package ShipLean.Backups --version 0.1.0-preview.1
```

`ShipLean.Backups.Testing` holds NUnit tests to run against your own run store and file source.

## The shortest registration

For an app on Postgres that copies no files. `BackupSettings` is your [`IBackupConfigReader`](docs/getting-started.md#the-settings-your-app-stores) and `RunStore` your [`IBackupRunStore`](docs/run-store.md).

```csharp
using ShipLean.Backups;

var builder = WebApplication.CreateBuilder(args);

builder.Services
    .AddBackups(new BackupsOptions("myapp", "My App", "MYAPP_BACKUP_"))
    .UsePostgres(services => services.GetRequiredService<IConfiguration>().GetConnectionString("app")!)
    .UseConfigReader<BackupSettings>()
    .UseInProcessRuns<RunStore>();

await builder.Build().RunAsync();
```

## Docs

- [Add backups to your app](docs/getting-started.md)
- [The run store](docs/run-store.md): the table your app keeps and what each method must do
- [Files](docs/files.md): choosing how they are copied
- [Destinations](docs/destinations.md): S3, S3-compatible servers and folders
- [Restore guide](docs/restore.md): copy it, fill in your app's names and give it to your operators
- [Backup file format](docs/backup-file-format.md): to read a backup without the package

To work on this repository, see [AGENTS.md](AGENTS.md). Licensed under [MIT](LICENSE).
