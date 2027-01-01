using Microsoft.Data.Sqlite;

namespace ShipLean.Backups.Tests.EndToEnd.Sqlite;

// The app's one SQLite file: notes, sign-in sessions, the list of its files and the run log.
public sealed class NotesDatabase(string path)
{
    public const string FileName = "notes.db";

    // Write-ahead logging, as most apps on SQLite run.
    private const string Schema = """
        PRAGMA journal_mode = wal;
        CREATE TABLE IF NOT EXISTS notes (id INTEGER PRIMARY KEY, body TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS sessions (id INTEGER PRIMARY KEY, token TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS files (key TEXT PRIMARY KEY, version INTEGER NOT NULL, content_type TEXT NOT NULL);
        CREATE TABLE IF NOT EXISTS deleted_files (key TEXT PRIMARY KEY, version INTEGER NOT NULL);
        CREATE TABLE IF NOT EXISTS backup_runs (
            id TEXT PRIMARY KEY, trigger_kind TEXT NOT NULL, state TEXT NOT NULL, scheduled_for INTEGER, started_at INTEGER NOT NULL,
            finished_at INTEGER, requested_by TEXT, generation INTEGER NOT NULL, object_key TEXT, database_bytes INTEGER,
            files_copied INTEGER, files_bytes INTEGER, files_missing INTEGER, error TEXT, pruned_at INTEGER, host TEXT NOT NULL,
            destination_id TEXT);
        """;

    public string ConnectionString { get; } = new SqliteConnectionStringBuilder { DataSource = path }.ToString();

    public async Task<SqliteConnection> OpenAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(ConnectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    // Before the app starts: SQLite leaves write-ahead logging only while no other connection has the file open.
    public async Task CreateAsync(bool writeAheadLog = true)
    {
        await ExecuteAsync(Schema);
        if (!writeAheadLog)
        {
            Close();
            await ExecuteAsync("PRAGMA journal_mode = delete");
        }
    }

    public async Task ExecuteAsync(string sql, params (string Name, object Value)[] values)
    {
        await using var connection = await OpenAsync(default);
        await using var command = Command(connection, sql, values);
        await command.ExecuteNonQueryAsync();
    }

    // Every statement of sql, or none of them.
    public async Task TransactAsync(string sql, params (string Name, object Value)[] values)
    {
        await using var connection = await OpenAsync(default);
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync();
        await using var command = Command(connection, sql, values);
        command.Transaction = transaction;
        await command.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
    }

    // Every row, its columns joined with '|'.
    public async Task<IReadOnlyList<string>> QueryAsync(string sql, params (string Name, object Value)[] values)
    {
        await using var connection = await OpenAsync(default);
        await using var command = Command(connection, sql, values);
        await using var reader = await command.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync())
        {
            var cells = new object[reader.FieldCount];
            reader.GetValues(cells);
            rows.Add(string.Join('|', cells));
        }

        return rows;
    }

    // Lets go of the pooled connections, so that the file can be deleted or replaced.
    public void Close()
    {
        using var connection = new SqliteConnection(ConnectionString);
        SqliteConnection.ClearPool(connection);
    }

    private static SqliteCommand Command(SqliteConnection connection, string sql, (string Name, object Value)[] values)
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in values)
        {
            command.Parameters.AddWithValue(name, value);
        }

        return command;
    }
}
