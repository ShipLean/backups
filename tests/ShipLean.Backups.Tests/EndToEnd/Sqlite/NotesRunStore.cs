using System.Globalization;
using Microsoft.Data.Sqlite;

namespace ShipLean.Backups.Tests.EndToEnd.Sqlite;

// The run log an app keeps in its own SQLite database, in plain Microsoft.Data.Sqlite. Times are UTC ticks and ids are
// lowercase text, so that ORDER BY gives the order .NET gives.
public sealed class NotesRunStore(NotesDatabase database) : IBackupRunStore
{
    private const string Columns =
        "id, trigger_kind, state, scheduled_for, started_at, finished_at, requested_by, generation, object_key, database_bytes, "
        + "files_copied, files_bytes, files_missing, error, pruned_at, host, destination_id";

    private const string Running = "SELECT id FROM backup_runs WHERE state = 'Running'";

    private const string CloseAbandoned =
        "UPDATE backup_runs SET state = 'Failed', error = $error, finished_at = $now WHERE id = $id AND state = 'Running'";

    private const string Occurrence = "SELECT COUNT(*) FROM backup_runs WHERE scheduled_for = $scheduled_for";

    private const string Insert =
        "INSERT INTO backup_runs (" + Columns + ") VALUES ($id, $trigger_kind, $state, $scheduled_for, $started_at, "
        + "$finished_at, $requested_by, $generation, $object_key, $database_bytes, $files_copied, $files_bytes, "
        + "$files_missing, $error, $pruned_at, $host, $destination_id)";

    private const string AnyRunning = "SELECT COUNT(*) FROM backup_runs WHERE state = 'Running'";

    private const string RecordDatabaseSql =
        "UPDATE backup_runs SET object_key = $key, database_bytes = $bytes WHERE id = $id AND state = 'Running'";

    private const string Succeed =
        "UPDATE backup_runs SET state = 'Succeeded', finished_at = $now, files_copied = $copied, files_bytes = $bytes, "
        + "files_missing = $missing WHERE id = $id AND state = 'Running'";

    private const string Fail =
        "UPDATE backup_runs SET state = 'Failed', finished_at = $now, error = $error WHERE id = $id AND state = 'Running'";

    private const string Candidates =
        "destination_id = $destination AND state IN ('Succeeded', 'Failed') AND object_key IS NOT NULL AND pruned_at IS NULL";

    private const string Claim =
        "UPDATE backup_runs SET pruned_at = $now WHERE " + Candidates
        + " AND id NOT IN (SELECT id FROM backup_runs WHERE " + Candidates + " ORDER BY started_at DESC, id DESC LIMIT $keep)"
        + " AND id IS NOT (SELECT id FROM backup_runs WHERE " + Candidates + " AND state = 'Succeeded' ORDER BY started_at DESC, id DESC LIMIT 1)"
        + " RETURNING " + Columns;

    private const string Recent =
        "SELECT " + Columns + " FROM backup_runs WHERE state <> 'Skipped' ORDER BY started_at DESC, id DESC LIMIT $count";

    private const string LastSuccess =
        "SELECT " + Columns + " FROM backup_runs WHERE state = 'Succeeded' ORDER BY started_at DESC, id DESC LIMIT 1";

    private const string LatestOccurrence = "SELECT MAX(scheduled_for) FROM backup_runs";

    public async Task<IReadOnlyList<Guid>> RunningAsync(CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = Command(connection, Running);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var ids = new List<Guid>();
        while (await reader.ReadAsync(cancellationToken))
        {
            ids.Add(Guid.Parse(reader.GetString(0)));
        }

        return ids;
    }

    public async Task<int> CloseAbandonedAsync(IReadOnlyList<Guid> ids, string error, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var closed = 0;
        foreach (var id in ids)
        {
            closed += await ExecuteAsync(CloseAbandoned, cancellationToken, ("$id", Text(id)), ("$error", error), ("$now", now.UtcTicks));
        }

        return closed;
    }

    public async Task<BackupRefusal?> TryAddRunningAsync(BackupRun run, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        // Takes the write lock at once, so the checks and the insert are one step.
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        if (run.Trigger == BackupTriggerKind.Scheduled
            && await CountAsync(connection, transaction, Occurrence, cancellationToken, ("$scheduled_for", Ticks(run.ScheduledFor))) > 0)
        {
            return BackupRefusal.OccurrenceTaken;
        }

        if (await CountAsync(connection, transaction, AnyRunning, cancellationToken) > 0)
        {
            return BackupRefusal.Busy;
        }

        await using var insert = Command(connection, Insert, Values(run));
        insert.Transaction = transaction;
        await insert.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return null;
    }

    public async Task<bool> RecordDatabaseAsync(Guid id, string objectKey, long bytes, CancellationToken cancellationToken) =>
        await ExecuteAsync(RecordDatabaseSql, cancellationToken, ("$id", Text(id)), ("$key", objectKey), ("$bytes", bytes)) == 1;

    public async Task<bool> SucceedAsync(Guid id, BackupOutcome outcome, DateTimeOffset now, CancellationToken cancellationToken) =>
        await ExecuteAsync(
            Succeed, cancellationToken, ("$id", Text(id)), ("$now", now.UtcTicks), ("$copied", outcome.FilesCopied),
            ("$bytes", outcome.FilesBytes), ("$missing", outcome.FilesMissing)) == 1;

    public async Task<bool> FailAsync(Guid id, string error, DateTimeOffset now, CancellationToken cancellationToken) =>
        await ExecuteAsync(Fail, cancellationToken, ("$id", Text(id)), ("$error", error), ("$now", now.UtcTicks)) == 1;

    public async Task<IReadOnlyList<BackupRun>> ClaimPruneAsync(string destinationId, int keepCount, DateTimeOffset now, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(keepCount, 1);
        await using var connection = await database.OpenAsync(cancellationToken);
        // The write lock from the start: a commit that only then asks for it can be refused without a second try.
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        await using var command = Command(connection, Claim, ("$destination", destinationId), ("$keep", keepCount), ("$now", now.UtcTicks));
        command.Transaction = transaction;
        var claimed = await ReadAsync(command, cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return claimed;
    }

    public Task<IReadOnlyList<BackupRun>> RecentAsync(int count, CancellationToken cancellationToken) =>
        RowsAsync(Recent, cancellationToken, ("$count", count));

    public async Task<BackupRun?> LastSuccessAsync(CancellationToken cancellationToken)
    {
        var rows = await RowsAsync(LastSuccess, cancellationToken);
        return rows.Count == 0 ? null : rows[0];
    }

    public async Task<DateTimeOffset?> LatestOccurrenceAsync(CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = Command(connection, LatestOccurrence);
        return await command.ExecuteScalarAsync(cancellationToken) is long ticks ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;
    }

    public async Task RecordSkippedAsync(BackupRun skipped, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(cancellationToken);
        if (await CountAsync(connection, transaction, Occurrence, cancellationToken, ("$scheduled_for", Ticks(skipped.ScheduledFor))) > 0)
        {
            return;
        }

        await using var insert = Command(connection, Insert, Values(skipped));
        insert.Transaction = transaction;
        await insert.ExecuteNonQueryAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    private static string Text(Guid id) => id.ToString("D", CultureInfo.InvariantCulture);

    private static long? Ticks(DateTimeOffset? time) => time?.UtcTicks;

    private static (string Name, object? Value)[] Values(BackupRun run) =>
    [
        ("$id", Text(run.Id)), ("$trigger_kind", run.Trigger.ToString()), ("$state", run.State.ToString()),
        ("$scheduled_for", Ticks(run.ScheduledFor)), ("$started_at", run.StartedAt.UtcTicks), ("$finished_at", Ticks(run.FinishedAt)),
        ("$requested_by", run.RequestedBy), ("$generation", run.PassphraseGeneration), ("$object_key", run.DatabaseObjectKey),
        ("$database_bytes", run.DatabaseBytes), ("$files_copied", run.FilesCopied), ("$files_bytes", run.FilesBytes),
        ("$files_missing", run.FilesMissing), ("$error", run.Error), ("$pruned_at", Ticks(run.PrunedAt)), ("$host", run.Host),
        ("$destination_id", run.DestinationId),
    ];

    private static SqliteCommand Command(SqliteConnection connection, string sql, params (string Name, object? Value)[] values)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values)
        {
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        }

        return command;
    }

    private static async Task<long> CountAsync(
        SqliteConnection connection, SqliteTransaction transaction, string sql, CancellationToken cancellationToken,
        params (string Name, object? Value)[] values)
    {
        await using var command = Command(connection, sql, values);
        command.Transaction = transaction;
        return (long)(await command.ExecuteScalarAsync(cancellationToken))!;
    }

    private async Task<int> ExecuteAsync(string sql, CancellationToken cancellationToken, params (string Name, object? Value)[] values)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = Command(connection, sql, values);
        return await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private async Task<IReadOnlyList<BackupRun>> RowsAsync(string sql, CancellationToken cancellationToken, params (string Name, object? Value)[] values)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        await using var command = Command(connection, sql, values);
        return await ReadAsync(command, cancellationToken);
    }

    private static async Task<IReadOnlyList<BackupRun>> ReadAsync(SqliteCommand command, CancellationToken cancellationToken)
    {
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var rows = new List<BackupRun>();
        while (await reader.ReadAsync(cancellationToken))
        {
            rows.Add(new BackupRun(
                Guid.Parse(reader.GetString(0)), Enum.Parse<BackupTriggerKind>(reader.GetString(1)),
                Enum.Parse<BackupRunState>(reader.GetString(2)), Time(reader, 3), Time(reader, 4)!.Value, Time(reader, 5),
                TextOrNull(reader, 6), reader.GetInt32(7), TextOrNull(reader, 8), Number(reader, 9), (int?)Number(reader, 10),
                Number(reader, 11), (int?)Number(reader, 12), TextOrNull(reader, 13), Time(reader, 14), reader.GetString(15),
                TextOrNull(reader, 16)));
        }

        return rows;
    }

    private static string? TextOrNull(SqliteDataReader reader, int column) => reader.IsDBNull(column) ? null : reader.GetString(column);

    private static long? Number(SqliteDataReader reader, int column) => reader.IsDBNull(column) ? null : reader.GetInt64(column);

    private static DateTimeOffset? Time(SqliteDataReader reader, int column) =>
        Number(reader, column) is { } ticks ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;
}
