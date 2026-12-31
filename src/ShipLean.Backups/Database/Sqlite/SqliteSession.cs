using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace ShipLean.Backups;

// An open connection whose statements stop when the token is cancelled.
internal sealed class SqliteSession : IDisposable
{
    // How long one try at a locked database lasts: the token is looked at between tries.
    public const int StepSeconds = 1;

    private static readonly TimeSpan LockedLimit = TimeSpan.FromSeconds(30);

    private readonly TimeProvider clock;
    private readonly SqliteConnection connection;
    private readonly CancellationToken cancellationToken;
    private readonly CancellationTokenRegistration interrupt;

    private SqliteSession(SqliteConnection connection, TimeProvider clock, CancellationToken cancellationToken)
    {
        this.clock = clock;
        this.connection = connection;
        this.cancellationToken = cancellationToken;
        var handle = connection.Handle!;
        interrupt = cancellationToken.Register(() => raw.sqlite3_interrupt(handle));
    }

    public string FileName => raw.sqlite3_db_filename(connection.Handle, "main").utf8_to_string();

    public static SqliteSession Open(string connectionString, TimeProvider clock, CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(connectionString);
        try
        {
            connection.Open();
            var session = new SqliteSession(connection, clock, cancellationToken);

            // Sorts, statement journals and the like stay in memory: SQLite's temporary files would hold plain text
            // outside the backup's temporary folder.
            session.Run("PRAGMA temp_store = MEMORY");
            return session;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public void DisableTriggers() => raw.sqlite3_db_config(connection.Handle, raw.SQLITE_DBCONFIG_ENABLE_TRIGGER, 0, out _);

    public void Run(string sql, string? value = null) => Execute(sql, value, command => command.ExecuteNonQuery());

    // The first column of the first row, or null when there is none.
    public string? Text(string sql, string? value = null) => Execute(sql, value, command => command.ExecuteScalar()?.ToString());

    public IReadOnlyList<(string Name, string Sql)> Pairs(string sql)
    {
        using var command = Command(sql, null);
        using var reader = command.ExecuteReader();
        var pairs = new List<(string, string)>();
        while (reader.Read())
        {
            pairs.Add((reader.GetString(0), reader.GetString(1)));
        }

        return pairs;
    }

    public void Dispose()
    {
        interrupt.Dispose();
        connection.Dispose();
    }

    // A locked database is tried again, in short steps, for as long as LockedLimit.
    private T Execute<T>(string sql, string? value, Func<SqliteCommand, T> execute)
    {
        var started = clock.GetTimestamp();
        while (true)
        {
            using var command = Command(sql, value);
            try
            {
                return execute(command);
            }
            catch (SqliteException exception) when (
                exception.SqliteErrorCode is raw.SQLITE_BUSY or raw.SQLITE_LOCKED && clock.GetElapsedTime(started) < LockedLimit)
            {
                // Command looks at the token before the next try.
            }
        }
    }

    // sql is one of the constants of the callers, or a statement that SQLite's own quoting built.
    private SqliteCommand Command(string sql, string? value)
    {
        // An interrupt only stops a statement that is running.
        cancellationToken.ThrowIfCancellationRequested();
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.CommandTimeout = StepSeconds;
        if (value is not null)
        {
            command.Parameters.AddWithValue("$value", value);
        }

        return command;
    }
}
