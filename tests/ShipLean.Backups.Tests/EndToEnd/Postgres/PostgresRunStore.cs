using Npgsql;

namespace ShipLean.Backups.Tests.EndToEnd.Postgres;

// The run log an app keeps in its own Postgres database: one table, one statement for each method.
public class PostgresRunStore(NpgsqlDataSource database) : IQueuedBackupRunStore
{
    // The indexes hold the rules. The one on scheduled_for comes first, so that it is the one reported when both are broken.
    public const string Schema = """
        CREATE TABLE backup_run (
            id uuid PRIMARY KEY, trigger int NOT NULL, state int NOT NULL, scheduled_for timestamptz, started_at timestamptz NOT NULL,
            finished_at timestamptz, requested_by text, generation int NOT NULL, object_key text, database_bytes bigint,
            files_copied int, files_bytes bigint, files_missing int, error text, pruned_at timestamptz, host text NOT NULL, destination_id text);
        CREATE UNIQUE INDEX backup_run_occurrence ON backup_run (scheduled_for);
        CREATE UNIQUE INDEX backup_run_running ON backup_run (state) WHERE state = 1;
        CREATE UNIQUE INDEX backup_run_queued ON backup_run (state) WHERE state = 0;
        """;

    // States as in BackupRunState: 0 Queued, 1 Running, 2 Succeeded, 3 Failed, 4 Skipped.
    private const string Values =
        "@id, @trigger, @state, @scheduled, @started, @finished, @by, @generation, @key, @bytes, @copied, @filesBytes, @missing, @error, @pruned, @host, @destination";

    private const string Insert = $"INSERT INTO backup_run VALUES ({Values})";
    private const string InsertQueued = $"INSERT INTO backup_run SELECT {Values} WHERE NOT EXISTS (SELECT 1 FROM backup_run WHERE state IN (0, 1)) ON CONFLICT DO NOTHING";
    private const string InsertSkipped = $"{Insert} ON CONFLICT (scheduled_for) DO NOTHING";
    private const string Start =
        "UPDATE backup_run SET state = @state, started_at = @started, generation = @generation, host = @host, destination_id = @destination WHERE id = @id AND state = 0";

    public async Task<IReadOnlyList<Guid>> RunningAsync(CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand("SELECT id FROM backup_run WHERE state = 1");
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var ids = new List<Guid>();
        while (await reader.ReadAsync(cancellationToken))
        {
            ids.Add(reader.GetGuid(0));
        }

        return ids;
    }

    public Task<int> CloseAbandonedAsync(IReadOnlyList<Guid> ids, string error, DateTimeOffset now, CancellationToken cancellationToken) =>
        ExecuteAsync(
            "UPDATE backup_run SET state = 3, error = @error, finished_at = @now WHERE id = ANY(@ids) AND state = 1", cancellationToken,
            ("ids", ids.ToArray()), ("error", error), ("now", now));

    public async Task<BackupRefusal?> TryAddRunningAsync(BackupRun run, CancellationToken cancellationToken)
    {
        try
        {
            await ExecuteAsync(Insert, cancellationToken, Row(run));
            return null;
        }
        catch (PostgresException refused) when (refused.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return refused.ConstraintName == "backup_run_occurrence" ? BackupRefusal.OccurrenceTaken : BackupRefusal.Busy;
        }
    }

    public async Task<bool> RecordDatabaseAsync(Guid id, string objectKey, long bytes, CancellationToken cancellationToken) =>
        await ExecuteAsync(
            "UPDATE backup_run SET object_key = @key, database_bytes = @bytes WHERE id = @id AND state = 1", cancellationToken,
            ("id", id), ("key", objectKey), ("bytes", bytes)) == 1;

    public async Task<bool> SucceedAsync(Guid id, BackupOutcome outcome, DateTimeOffset now, CancellationToken cancellationToken) =>
        await ExecuteAsync(
            "UPDATE backup_run SET state = 2, files_copied = @copied, files_bytes = @bytes, files_missing = @missing, finished_at = @now WHERE id = @id AND state = 1",
            cancellationToken,
            ("id", id), ("copied", outcome.FilesCopied), ("bytes", outcome.FilesBytes), ("missing", outcome.FilesMissing), ("now", now)) == 1;

    public async Task<bool> FailAsync(Guid id, string error, DateTimeOffset now, CancellationToken cancellationToken) =>
        await ExecuteAsync(
            "UPDATE backup_run SET state = 3, error = @error, finished_at = @now WHERE id = @id AND state = 1", cancellationToken,
            ("id", id), ("error", error), ("now", now)) == 1;

    public Task<IReadOnlyList<BackupRun>> ClaimPruneAsync(string destinationId, int keepCount, DateTimeOffset now, CancellationToken cancellationToken) =>
        QueryAsync(
            """
            UPDATE backup_run SET pruned_at = @now
            WHERE pruned_at IS NULL
              AND id IN (SELECT id FROM backup_run WHERE destination_id = @destination AND state IN (2, 3) AND object_key IS NOT NULL AND pruned_at IS NULL
                         ORDER BY started_at DESC, id DESC OFFSET @keep)
              AND id IS DISTINCT FROM (SELECT id FROM backup_run WHERE destination_id = @destination AND state = 2 ORDER BY started_at DESC, id DESC LIMIT 1)
            RETURNING *
            """,
            cancellationToken, ("destination", destinationId), ("keep", keepCount), ("now", now));

    public Task<IReadOnlyList<BackupRun>> RecentAsync(int count, CancellationToken cancellationToken) =>
        QueryAsync("SELECT * FROM backup_run WHERE state <> 4 ORDER BY started_at DESC, id DESC LIMIT @count", cancellationToken, ("count", count));

    public async Task<BackupRun?> LastSuccessAsync(CancellationToken cancellationToken) =>
        (await QueryAsync("SELECT * FROM backup_run WHERE state = 2 ORDER BY started_at DESC, id DESC LIMIT 1", cancellationToken)).SingleOrDefault();

    public virtual async Task<DateTimeOffset?> LatestOccurrenceAsync(CancellationToken cancellationToken)
    {
        await using var command = database.CreateCommand("SELECT max(scheduled_for) FROM backup_run");
        return await command.ExecuteScalarAsync(cancellationToken) is DateTime latest ? new DateTimeOffset(latest, TimeSpan.Zero) : null;
    }

    public Task RecordSkippedAsync(BackupRun skipped, CancellationToken cancellationToken) =>
        ExecuteAsync(InsertSkipped, cancellationToken, Row(skipped));

    public async Task<bool> TryAddQueuedAsync(BackupRun run, CancellationToken cancellationToken) =>
        await ExecuteAsync(InsertQueued, cancellationToken, Row(run)) == 1;

    public async Task<BackupRun?> NextQueuedAsync(CancellationToken cancellationToken) =>
        (await QueryAsync("SELECT * FROM backup_run WHERE state = 0", cancellationToken)).SingleOrDefault();

    public async Task<bool> FailQueuedAsync(Guid id, string error, DateTimeOffset now, CancellationToken cancellationToken) =>
        await ExecuteAsync(
            "UPDATE backup_run SET state = 3, error = @error, finished_at = @now WHERE id = @id AND state = 0", cancellationToken,
            ("id", id), ("error", error), ("now", now)) == 1;

    public async Task<bool> TryStartQueuedAsync(BackupRun running, CancellationToken cancellationToken)
    {
        try
        {
            return await ExecuteAsync(Start, cancellationToken, Row(running)) == 1;
        }
        catch (PostgresException refused) when (refused.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return false;
        }
    }

    private static (string, object?)[] Row(BackupRun run) =>
    [
        ("id", run.Id), ("trigger", (int)run.Trigger), ("state", (int)run.State), ("scheduled", run.ScheduledFor), ("started", run.StartedAt),
        ("finished", run.FinishedAt), ("by", run.RequestedBy), ("generation", run.PassphraseGeneration), ("key", run.DatabaseObjectKey),
        ("bytes", run.DatabaseBytes), ("copied", run.FilesCopied), ("filesBytes", run.FilesBytes), ("missing", run.FilesMissing),
        ("error", run.Error), ("pruned", run.PrunedAt), ("host", run.Host), ("destination", run.DestinationId),
    ];

    private static BackupRun Read(NpgsqlDataReader row) => new(
        row.GetGuid(0), (BackupTriggerKind)row.GetInt32(1), (BackupRunState)row.GetInt32(2), Value<DateTimeOffset?>(row, 3),
        row.GetFieldValue<DateTimeOffset>(4), Value<DateTimeOffset?>(row, 5), Value<string>(row, 6), row.GetInt32(7), Value<string>(row, 8),
        Value<long?>(row, 9), Value<int?>(row, 10), Value<long?>(row, 11), Value<int?>(row, 12), Value<string>(row, 13),
        Value<DateTimeOffset?>(row, 14), row.GetString(15), Value<string>(row, 16));

    private static T? Value<T>(NpgsqlDataReader row, int column) => row.IsDBNull(column) ? default : row.GetFieldValue<T>(column);

    private async Task<int> ExecuteAsync(string sql, CancellationToken cancellationToken, params (string Name, object? Value)[] parameters)
    {
        await using var command = Command(sql, parameters);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<IReadOnlyList<BackupRun>> QueryAsync(string sql, CancellationToken cancellationToken, params (string Name, object? Value)[] parameters)
    {
        await using var command = Command(sql, parameters);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<BackupRun>();
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(Read(reader));
        }

        return rows;
    }

    private NpgsqlCommand Command(string sql, (string Name, object? Value)[] parameters)
    {
        var command = database.CreateCommand(sql);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }
}
