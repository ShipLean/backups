# Add backups to your app

You write two or three small classes and one registration. The package does the rest: the schedule, the database copy, encryption, upload, pruning and the restore commands.

## Install

```sh
dotnet add package ShipLean.Backups --version 0.1.0-preview.1
```

An app on SQLite also adds the native library, because the package brings none:

```sh
dotnet add package SQLitePCLRaw.bundle_e_sqlite3 --version 3.0.5
```

SQLite 3.28.0 or later is needed. An older one is refused when a backup runs.

## Names

`BackupsOptions` holds every name that is yours:

```csharp
using ShipLean.Backups;

public static class AppBackups
{
    public static readonly BackupsOptions Options = new("myapp", "My App", "MYAPP_BACKUP_")
    {
        FilesName = "attachments",
    };

    // Used by the file source and by the restore commands.
    public const FileCopyMode FilesMode = FileCopyMode.OneObjectPerFile;
}
```

| Value | Used for |
|---|---|
| `Product` (`myapp`) | Names of backup objects and temporary files. Lowercase letters, digits and hyphens. Changing it later means older backups are no longer recognised for pruning. |
| `DisplayName` (`My App`) | Messages people read. |
| `SettingsPrefix` (`MYAPP_BACKUP_`) | Comes before the three settings below. |
| `FilesName` (`files`) | What messages call your files. |
| `MeterName` (the display name) | The meter. |
| `RunsInstrument` (`myapp.backup.runs`) | The counter of finished runs. |

The package reads three settings from your app's configuration, such as environment variables:

| Setting | What it does |
|---|---|
| `MYAPP_BACKUP_TEMP` | Folder for temporary files. The default is the system temporary folder. Each run writes its encrypted backup there before the upload. On SQLite the plain database copy is there at the same time, so allow about twice the database's size, or three times when you leave out rows. With `AddFolder` or `InRunArchive`, a plain copy of the database is written there on Postgres too, and the folders and archived files add to the size of the backup. |
| `MYAPP_BACKUP_PG_DUMP` | Path of `pg_dump`. The default is the `pg_dump` on `PATH`. |
| `MYAPP_BACKUP_PASSPHRASE` | Read by the restore commands only. Without it they read one line from standard input. |

## Register on Postgres

```csharp
using ShipLean.Backups;

var builder = WebApplication.CreateBuilder(args);

builder.Services
    .AddBackups(AppBackups.Options)
    .UsePostgres(
        services => services.GetRequiredService<IConfiguration>().GetConnectionString("app")!,
        new PostgresCopyOptions { ExcludeRowsOf = ["public.sessions"] })
    .UseConfigReader<BackupSettings>()
    .UseInProcessRuns<RunStore>()
    .UseFiles<AppFiles>()
    .AddFolder(services => new BackupFolder("keys", "/data/keys"))
    .AddObserver<BackupUsage>();

await builder.Build().RunAsync();
```

`UseFiles`, `AddFolder` and `AddObserver` are optional. Call `UseFiles` at most once ([files.md](files.md) says how to choose its rules) and `AddFolder` once for each folder. An observer is told when a run has finished. Everything you register is a singleton, so a class that uses EF Core takes a context factory, not a context.

The connection string:

- Should go straight to Postgres. The package holds a lock on a session of its own, so that only one backup runs across all instances, and it sets `idle_session_timeout` as a startup option. PgBouncer refuses that option by default, in every mode, so every start fails. It works through PgBouncer only in session mode with `options` in `ignore_startup_parameters`. In transaction mode with that setting, two backups can run at once.
- `pg_dump` gets `Host`, `Port`, `Database`, `Username`, `Password`, `SSL Mode`, `Root Certificate`, `SSL Certificate`, `SSL Key` and `Gss Encryption Mode` from it. Pool and timeout settings, `Search Path`, `Application Name`, `Timezone`, `Include Error Detail` and `No Reset On Close` are ignored. Any other setting that isn't at its default fails the backup, and so do several hosts.
- Must name a host when you leave out rows.

Don't let a backup run during a migration. A table that is truncated or rewritten just as the backup starts can come out empty in a dump that succeeds. Plain `pg_dump` can do this too.

`ExcludeRowsOf` keeps a table but leaves its rows out of the backup. Name each table `schema.table`, exactly as the database has it. A name with a dot in it can't be listed. The run fails, with a message, when:

- there is no such table, or it is a view, a materialized view, a partitioned or foreign table, or a sequence;
- a table that inherits from it, or one of its partitions, isn't listed too;
- a table that keeps its rows has a foreign key to it. Leave out both tables or drop the reference.

A partition you add after writing the list isn't on it, and its rows are copied. When a listed name isn't plain ASCII, the dump is written in UTF-8, which fails for a `SQL_ASCII` database that holds other bytes.

### `pg_dump` in your image

`pg_dump` must be at least as new as the server. For a Postgres 18 server:

```dockerfile
FROM mcr.microsoft.com/dotnet/aspnet:10.0
RUN apt-get update \
 && apt-get install -y --no-install-recommends ca-certificates curl \
 && install -d /usr/share/postgresql-common/pgdg \
 && curl -fsSL -o /usr/share/postgresql-common/pgdg/apt.postgresql.org.asc https://www.postgresql.org/media/keys/ACCC4CF8.asc \
 && . /etc/os-release \
 && echo "deb [signed-by=/usr/share/postgresql-common/pgdg/apt.postgresql.org.asc] https://apt.postgresql.org/pub/repos/apt $VERSION_CODENAME-pgdg main" > /etc/apt/sources.list.d/pgdg.list \
 && apt-get update \
 && apt-get install -y --no-install-recommends postgresql-client-18 \
 && rm -rf /var/lib/apt/lists/*
```

## Register on SQLite

```csharp
using ShipLean.Backups;

var builder = WebApplication.CreateBuilder(args);

builder.Services
    .AddBackups(AppBackups.Options)
    .UseSqlite(
        services => "Data Source=/data/app.db",
        new SqliteCopyOptions { ExcludeRowsOf = ["sessions"] })
    .UseConfigReader<BackupSettings>()
    .UseInProcessRuns<RunStore>();

await builder.Build().RunAsync();
```

The lock is in memory, so run one process. The copy is made with `VACUUM INTO` while your app writes. In WAL mode writes carry on. Without WAL your app's commits wait while the copy runs, so turn WAL on if the database is large.

A copy fails, with a message, when:

- a killed app left a rollback journal behind;
- the database is in WAL mode, nothing has it open, and its folder can't be written;
- the schema uses collations or functions that your app registers itself.

When you leave out rows with `ExcludeRowsOf`:

- Also list every table that holds its own copy of those rows, such as a full-text table filled by triggers.
- List any full-text index over a view of them.
- Nothing checks foreign keys. Rows that refer to left-out rows are kept, and point at nothing after a restore.

## The settings your app stores

Implement `IBackupConfigReader` over your own settings row. Return `null` until something has been saved. The package reads it each minute for the schedule and at the start of every run.

```csharp
using ShipLean.Backups;

// Replace the constant with a read of your own table.
public sealed class BackupSettings : IBackupConfigReader
{
    public Task<BackupConfig?> ReadAsync(CancellationToken cancellationToken) =>
        Task.FromResult<BackupConfig?>(new BackupConfig(
            Enabled: true,
            Destination: new BackupDestinationConfig(
                BackupDestinationConfig.FolderProvider, null, new FolderDestinationConfig("/mnt/share/backups")),
            Cron: "0 2 * * *",
            KeepCount: 14,
            IncludeFiles: true,
            Passphrase: "a long passphrase",
            PassphraseGeneration: 1,
            UpdatedAt: new DateTimeOffset(2026, 1, 1, 0, 0, 0, TimeSpan.Zero)));
}
```

- Store the passphrase and the S3 secret key encrypted.
- Add 1 to `PassphraseGeneration` every time the passphrase changes, starting at 1. Each backup's name carries the number, and that is how a person restoring knows which passphrase opens it.
- Keep `Enabled` in a database column that one SQL statement can change. After a restore, the person restoring switches the schedule off there before the app starts. Name the table and column in your [restore guide](restore.md#6-switch-the-backup-schedule-off).
- Set `UpdatedAt` on every save. The schedule counts from it, and saving again is how a person accepts an empty backup folder ([destinations.md](destinations.md#folders)).
- `Cron` has five fields, is in UTC and must leave at least an hour between runs.
- `KeepCount` is how many backups to keep, 1 to 365. A run whose database was uploaded counts even if copying the files then failed. The newest complete backup is always kept on top of that.
- `IncludeFiles` says whether the file source is copied. Folders are always backed up.

The run log is a table of yours: see [run-store.md](run-store.md). Where a web process can't run the backup itself, use `UseQueuedRuns<RunStore>(runsJobs: false)` there and `UseQueuedRuns<RunStore>(runsJobs: true)` in the worker. Both need Postgres and the config reader. `UseInProcessRuns` and `UseQueuedRuns` exclude each other.

## Build a settings page

```csharp
using ShipLean.Backups;
using ShipLean.Backups.Rules;

public sealed class BackupPage(
    BackupSettingsRules rules, IBackupCron cron, IBackupDestinationFactory destinations, IBackupTrigger trigger,
    IBackupRunStore runs, IBackupLock backupLock, IBackupConfigReader settings, TimeProvider clock)
{
    // The first error is the one to show. Check Error, not Value: a refused number has the Value 0.
    public BackupSettingsError? Check(BackupDestinationConfig destination, string schedule, int keep, string? newPassphrase) =>
        BackupSettingsRules.Destination(destination).Error
        ?? rules.Cron(schedule).Error
        ?? BackupSettingsRules.KeepCount(keep).Error
        ?? (newPassphrase is null ? null : BackupSettingsRules.Passphrase(newPassphrase).Error);

    // For "Test connection": writes, reads and deletes a small object.
    public async Task<BackupProbeResult> TestAsync(BackupDestinationConfig destination, CancellationToken cancellationToken)
    {
        await using var target = destinations.Create(destination);
        return await target.ProbeAsync(cancellationToken);
    }

    // For "Back up now". It returns as soon as the run has started or been queued.
    public Task<BackupTriggerResult> BackUpNowAsync(string user, CancellationToken cancellationToken) =>
        trigger.RequestAsync(BackupTriggerKind.Manual, user, scheduledFor: null, cancellationToken);

    public BackupCronPreview Preview(string schedule) => cron.Preview(schedule, clock.GetUtcNow());

    public async Task<BackupHealth> HealthAsync(CancellationToken cancellationToken)
    {
        var saved = await settings.ReadAsync(cancellationToken);
        return BackupHealthRule.Compute(
            saved is null ? null : new BackupScheduleState(saved.Enabled, saved.Cron, saved.UpdatedAt),
            await runs.RecentAsync(20, cancellationToken),
            await backupLock.IsHeldAsync(cancellationToken),
            await runs.LastSuccessAsync(cancellationToken),
            cron,
            clock.GetUtcNow());
    }
}
```

Register `BackupPage` yourself. About the rules:

- `BackupSettingsRules.Destination` returns the trimmed, normalised destination in `Value`. Save that one.
- It throws `ArgumentNullException` when the destination, or the block its provider names, is null.
- It accepts a null `SecretKey`, for you to fill from your saved settings.
- `Passphrase` refuses null. Call it only for a new passphrase.

`IBackupRunStore.RecentAsync` gives you the history to show. A refused `RequestAsync` sets `Refusal` instead of `Run`.

## Add the restore commands

Your app's image restores its own backups. Hand the arguments to the package before you build the host, so that a restore never starts the app:

```csharp
using ShipLean.Backups;
using ShipLean.Backups.Cli;

if (args.Length > 0 && BackupCli.Handles(args[0]))
{
    var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();
    return await BackupCli.RunAsync(
        args, Console.In, Console.Out, Console.Error, configuration,
        new BackupCliOptions(
            AppBackups.Options, settings => new DiskFileTarget(settings), "MYAPP_FILES_ROOT", AppBackups.FilesMode));
}

var builder = WebApplication.CreateBuilder(args);
// Register your services and backups here.
await builder.Build().RunAsync();
return 0;
```

The verbs are `decrypt-backup` and `restore-blobs`. `restore-blobs` puts files through your `IBackupFileTarget`, which is opened from configuration alone. `"MYAPP_FILES_ROOT"` names the settings it reads; the usage text prints it. The last argument is the `mode` of your file source. Keep both on one constant: nothing notices when they differ, and a restore can then bring back old files. With `InRunArchive`, `restore-blobs` refuses a downloaded folder whose newest backup is an archive and asks for that archive, so that copies from before a change of mode are never taken for the newest files. For bad settings, throw `FormatException`, `ArgumentException` or `InvalidOperationException` with a message that names the setting and not its value.

```csharp
using ShipLean.Backups;

public sealed class DiskFileTarget : IBackupFileTarget
{
    private readonly string _root;

    public DiskFileTarget(IConfiguration configuration) =>
        _root = Path.GetFullPath(configuration["MYAPP_FILES_ROOT"]
            ?? throw new InvalidOperationException("Set MYAPP_FILES_ROOT to the folder that holds the files."));

    public Task<bool> ExistsAsync(string key, CancellationToken cancellationToken) =>
        Task.FromResult(File.Exists(PathOf(key)));

    public async Task PutAsync(string key, Stream content, string contentType, CancellationToken cancellationToken)
    {
        var path = PathOf(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Written beside its name and renamed, so a failure doesn't leave half a file that a later run would skip.
        var partial = path + ".tmp";
        await using (var file = File.Create(partial))
        {
            await content.CopyToAsync(file, cancellationToken);
        }

        File.Move(partial, path, overwrite: true);
    }

    // A key is a relative path with "/". This refuses what would still leave the folder, such as "C:" on Windows.
    private string PathOf(string key)
    {
        var path = Path.GetFullPath(Path.Combine(_root, key));
        return path.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal)
            ? path
            : throw new InvalidOperationException("A file key leaves the files folder.");
    }
}
```

`content` can't seek, so don't rely on its `Length`. An app that copies no files still passes a target; nothing calls it unless someone runs `restore-blobs`.

Then copy [restore.md](restore.md) into your own docs and fill in your names. Try it once on a spare machine before you need it.
