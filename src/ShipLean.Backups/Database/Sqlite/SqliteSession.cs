using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace ShipLean.Backups;

// An open connection whose statements stop when the token is cancelled.
internal sealed class SqliteSession : IDisposable
{
    private readonly SqliteConnection connection;
    private readonly CancellationToken cancellationToken;
    private readonly CancellationTokenRegistration interrupt;

    private SqliteSession(SqliteConnection connection, CancellationToken cancellationToken)
    {
        this.connection = connection;
        this.cancellationToken = cancellationToken;
        var handle = connection.Handle!;
        interrupt = cancellationToken.Register(() => raw.sqlite3_interrupt(handle));
    }

    public string FileName => raw.sqlite3_db_filename(connection.Handle, "main").utf8_to_string();

    public static SqliteSession Open(string connectionString, CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(connectionString);
        try
        {
            connection.Open();
            return new SqliteSession(connection, cancellationToken);
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    public void DisableTriggers() => raw.sqlite3_db_config(connection.Handle, raw.SQLITE_DBCONFIG_ENABLE_TRIGGER, 0, out _);

    public void Run(string sql, string? value = null)
    {
        using var command = Command(sql, value);
        command.ExecuteNonQuery();
    }

    // The first column of the first row, or null when there is none.
    public string? Text(string sql, string? value = null)
    {
        using var command = Command(sql, value);
        return command.ExecuteScalar()?.ToString();
    }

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

    // sql is one of the constants of the callers, or a statement that SQLite's own quoting built.
    private SqliteCommand Command(string sql, string? value)
    {
        // An interrupt only stops a statement that is running.
        cancellationToken.ThrowIfCancellationRequested();
        var command = connection.CreateCommand();
        command.CommandText = sql;
        if (value is not null)
        {
            command.Parameters.AddWithValue("$value", value);
        }

        return command;
    }
}
