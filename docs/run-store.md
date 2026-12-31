# The run store

Your app keeps the log of backup runs in a table of its own and implements `IBackupRunStore` over it. The package uses the log to start each scheduled run once, to know what to prune and to show history. Rows are never deleted.

Use `IQueuedBackupRunStore` instead if a separate worker runs the backups (`UseQueuedRuns`).

## The table

Postgres:

```sql
CREATE TABLE backup_runs (
    id                    uuid PRIMARY KEY,
    trigger_kind          text NOT NULL,
    state                 text NOT NULL,
    scheduled_for         timestamptz,
    started_at            timestamptz NOT NULL,
    finished_at           timestamptz,
    requested_by          text,
    passphrase_generation integer NOT NULL,
    database_object_key   text,
    database_bytes        bigint,
    files_copied          integer,
    files_bytes           bigint,
    files_missing         integer,
    error                 text,
    pruned_at             timestamptz,
    host                  text NOT NULL,
    destination_id        text
);
CREATE UNIQUE INDEX backup_runs_one_running ON backup_runs (state) WHERE state = 'Running';
CREATE UNIQUE INDEX backup_runs_one_queued ON backup_runs (state) WHERE state = 'Queued';
CREATE UNIQUE INDEX backup_runs_occurrence ON backup_runs (scheduled_for) WHERE scheduled_for IS NOT NULL;
```

SQLite, with times as Unix milliseconds in UTC and ids as lowercase text such as `0199b2c4-...`:

```sql
CREATE TABLE backup_runs (
    id                    TEXT PRIMARY KEY,
    trigger_kind          TEXT NOT NULL,
    state                 TEXT NOT NULL,
    scheduled_for         INTEGER,
    started_at            INTEGER NOT NULL,
    finished_at           INTEGER,
    requested_by          TEXT,
    passphrase_generation INTEGER NOT NULL,
    database_object_key   TEXT,
    database_bytes        INTEGER,
    files_copied          INTEGER,
    files_bytes           INTEGER,
    files_missing         INTEGER,
    error                 TEXT,
    pruned_at             INTEGER,
    host                  TEXT NOT NULL,
    destination_id        TEXT
);
CREATE UNIQUE INDEX backup_runs_one_running ON backup_runs (state) WHERE state = 'Running';
CREATE UNIQUE INDEX backup_runs_one_queued ON backup_runs (state) WHERE state = 'Queued';
CREATE UNIQUE INDEX backup_runs_occurrence ON backup_runs (scheduled_for) WHERE scheduled_for IS NOT NULL;
```

The three unique indexes are what make the store safe with several instances: one running row, one queued row and one row per scheduled time.

`trigger_kind` holds the name of the `BackupTriggerKind` value (`Scheduled`, `Manual`) and `state` that of the `BackupRunState` value (`Queued`, `Running`, `Succeeded`, `Failed`, `Skipped`). The indexes and statements on this page depend on those names.

`files_missing` can be left out if all your file sources use `FailRun`; read it back as 0.

## What each method must do

Every method is one atomic statement or transaction. Writes can arrive late, from a process that has lost the lock, so a run's writes must do nothing once its row has left the state they expect. With EF Core, close a run with one conditional `UPDATE` (`ExecuteUpdateAsync` with the state in `Where`), never with read, check and save.

The statements below work on both databases unless they say otherwise. `@name` is a parameter.

**`RunningAsync`**: the ids of all running rows.

```sql
SELECT id FROM backup_runs WHERE state = 'Running';
```

**`CloseAbandonedAsync`**: mark those of the given ids that are still running as failed, and return how many. On Postgres:

```sql
UPDATE backup_runs SET state = 'Failed', error = @error, finished_at = @now
WHERE id = ANY(@ids) AND state = 'Running';
```

On SQLite, pass the ids as one JSON array of strings:

```sql
UPDATE backup_runs SET state = 'Failed', error = @error, finished_at = @now
WHERE id IN (SELECT value FROM json_each(@ids)) AND state = 'Running';
```

**`TryAddRunningAsync`**: add the row and return `null`. Return `OccurrenceTaken` when a scheduled run's `ScheduledFor` already has a row, and `Busy` when another row is running. Let the indexes decide:

```sql
INSERT INTO backup_runs (
    id, trigger_kind, state, scheduled_for, started_at, finished_at, requested_by, passphrase_generation,
    database_object_key, database_bytes, files_copied, files_bytes, files_missing, error, pruned_at, host, destination_id)
VALUES (
    @id, @trigger_kind, @state, @scheduled_for, @started_at, @finished_at, @requested_by, @passphrase_generation,
    @database_object_key, @database_bytes, @files_copied, @files_bytes, @files_missing, @error, @pruned_at, @host, @destination_id)
ON CONFLICT DO NOTHING;
```

When no row was added, ask why:

```sql
SELECT count(*) FROM backup_runs WHERE scheduled_for = @scheduled_for;
```

A count above 0 means `OccurrenceTaken`, otherwise `Busy`.

**`RecordDatabaseAsync`**: called once the database backup is uploaded. Return `false` when the row is no longer running.

```sql
UPDATE backup_runs SET database_object_key = @key, database_bytes = @bytes
WHERE id = @id AND state = 'Running';
```

**`SucceedAsync`** and **`FailAsync`**: close a running row. Return `false` when it is no longer running.

```sql
UPDATE backup_runs SET state = 'Succeeded', finished_at = @now,
    files_copied = @files_copied, files_bytes = @files_bytes, files_missing = @files_missing
WHERE id = @id AND state = 'Running';
```

```sql
UPDATE backup_runs SET state = 'Failed', error = @error, finished_at = @now
WHERE id = @id AND state = 'Running';
```

**`ClaimPruneAsync`**: among this destination's succeeded and failed rows that have a database object and aren't pruned, set `PrunedAt` on all but the newest `keepCount` (by `StartedAt`, then `Id`) and return them. Never claim the newest succeeded row, even when it isn't among the newest: it is the last backup known to be complete. `keepCount` is at least 1. On Postgres:

```sql
UPDATE backup_runs SET pruned_at = @now
WHERE pruned_at IS NULL
  AND id IN (
    SELECT id FROM backup_runs
    WHERE destination_id = @destination AND state IN ('Succeeded', 'Failed')
      AND database_object_key IS NOT NULL AND pruned_at IS NULL
    ORDER BY started_at DESC, id DESC
    OFFSET @keep)
  AND id IS DISTINCT FROM (
    SELECT id FROM backup_runs
    WHERE destination_id = @destination AND state = 'Succeeded'
      AND database_object_key IS NOT NULL AND pruned_at IS NULL
    ORDER BY started_at DESC, id DESC
    LIMIT 1)
RETURNING *;
```

On SQLite:

```sql
UPDATE backup_runs SET pruned_at = @now
WHERE pruned_at IS NULL
  AND id IN (
    SELECT id FROM backup_runs
    WHERE destination_id = @destination AND state IN ('Succeeded', 'Failed')
      AND database_object_key IS NOT NULL AND pruned_at IS NULL
    ORDER BY started_at DESC, id DESC
    LIMIT -1 OFFSET @keep)
  AND id IS NOT (
    SELECT id FROM backup_runs
    WHERE destination_id = @destination AND state = 'Succeeded'
      AND database_object_key IS NOT NULL AND pruned_at IS NULL
    ORDER BY started_at DESC, id DESC
    LIMIT 1)
RETURNING *;
```

**`RecentAsync`**: the newest rows first, without skipped ones. Return up to `count`; the package sometimes asks for many.

```sql
SELECT * FROM backup_runs WHERE state <> 'Skipped' ORDER BY started_at DESC, id DESC LIMIT @count;
```

**`LastSuccessAsync`**: the newest succeeded row, or `null`.

```sql
SELECT * FROM backup_runs WHERE state = 'Succeeded' ORDER BY started_at DESC, id DESC LIMIT 1;
```

**`LatestOccurrenceAsync`**: the latest `ScheduledFor` of any row, or `null`.

```sql
SELECT max(scheduled_for) FROM backup_runs;
```

**`RecordSkippedAsync`**: add the skipped row, and do nothing when its scheduled time already has a row. Use the `INSERT ... ON CONFLICT DO NOTHING` above.

### For queued runs

**`TryAddQueuedAsync`**: add a manual run that waits for the worker. Return `false` when a row is already queued or running.

```sql
INSERT INTO backup_runs (
    id, trigger_kind, state, scheduled_for, started_at, finished_at, requested_by, passphrase_generation,
    database_object_key, database_bytes, files_copied, files_bytes, files_missing, error, pruned_at, host, destination_id)
SELECT
    @id, @trigger_kind, @state, @scheduled_for, @started_at, @finished_at, @requested_by, @passphrase_generation,
    @database_object_key, @database_bytes, @files_copied, @files_bytes, @files_missing, @error, @pruned_at, @host, @destination_id
WHERE NOT EXISTS (SELECT 1 FROM backup_runs WHERE state IN ('Queued', 'Running'))
ON CONFLICT DO NOTHING;
```

**`NextQueuedAsync`**: the oldest queued row, or `null`.

```sql
SELECT * FROM backup_runs WHERE state = 'Queued' ORDER BY started_at, id LIMIT 1;
```

**`FailQueuedAsync`**: fail a request that can't be started. Return `false` when the row is no longer queued.

```sql
UPDATE backup_runs SET state = 'Failed', error = @error, finished_at = @now
WHERE id = @id AND state = 'Queued';
```

**`TryStartQueuedAsync`**: turn the queued row into a running one with the worker's values, `StartedAt` included. Return `false` when the row is no longer queued or another is running. If the one-running index refuses the update, return `false` too.

```sql
UPDATE backup_runs SET state = 'Running', started_at = @started_at, passphrase_generation = @passphrase_generation,
    host = @host, destination_id = @destination_id
WHERE id = @id AND state = 'Queued' AND NOT EXISTS (SELECT 1 FROM backup_runs WHERE state = 'Running');
```

## Test your store

The `ShipLean.Backups.Testing` package holds these promises as NUnit tests. Add it to your test project, which also needs `Microsoft.NET.Test.Sdk` and `NUnit3TestAdapter`, derive from `BackupRunStoreContract` (or `QueuedBackupRunStoreContract` for a queued store) and give it an empty store over a real database:

```sh
dotnet add package ShipLean.Backups.Testing --version 0.1.0-preview.1
```

```csharp
using ShipLean.Backups;
using ShipLean.Backups.Testing.Runs;

// The attribute also matters: NUnit finds no tests in an assembly that names nothing from NUnit itself.
[NUnit.Framework.TestFixture]
public sealed class RunStoreTests : QueuedBackupRunStoreContract
{
    // An empty table on every call. Here RunStore takes a connection string and creates its own table.
    protected override async Task<IBackupRunStore> CreateAsync()
    {
        var store = new RunStore(Environment.GetEnvironmentVariable("TEST_DB")!);
        await store.RecreateTableAsync();
        return store;
    }

    protected override Task<int> CountRowsAsync(IBackupRunStore store) => ((RunStore)store).CountAsync();
}
```

Override `RequestedBy` if your column has a foreign key to users, `KeepsFilesMissing` if you have no column for it, and `OpenAnotherAsync` if one store instance can't be used concurrently. The package also has `BackupLockContract` for a lock of your own.
